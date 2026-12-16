using System.Text.Json;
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
    private string? _logoFor;
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

    /// <summary>Raised with (tile address, picture bytes, file extension) when a site's logo is found.</summary>
    public event Action<string, byte[], string>? LogoFound;

    /// <summary>
    /// Asks for the logo of the site whose tile is <paramref name="tileUrl"/>. Once its page has loaded in this browser,
    /// Foreman reads the logo the page itself shows (the picture in its header marked as the logo, or the icon the
    /// site gives for home screens), the same way a browser picks a bookmark icon.
    /// </summary>
    public void WantLogo(string? tileUrl) => _logoFor = string.IsNullOrWhiteSpace(tileUrl) ? null : tileUrl;

    // Runs in the page. Returns the best logo it can see as JSON: { kind: "svg", svg } or { kind: "url", url }.
    private const string FindLogoScript = """
        (() => {
          const abs = u => { try { return new URL(u, location.href).href; } catch { return ""; } };
          const visible = e => { const r = e.getBoundingClientRect(); return r.width >= 40 && r.height >= 14 && r.top < 260 && r.bottom > 0; };
          const hint = e => [e.getAttribute("alt"), e.getAttribute("class"), e.id, e.getAttribute("aria-label"), e.getAttribute("src"),
                             e.closest("a") && e.closest("a").getAttribute("class"), e.closest("[class*=logo i],[id*=logo i]") ? "logo" : ""].join(" ");
          const cands = [];
          document.querySelectorAll("img, svg").forEach(e => {
            if (!visible(e) || !/logo|brand/i.test(hint(e))) return;
            const r = e.getBoundingClientRect(), home = e.closest("a") && /^\/?$|^https?:\/\/[^/]+\/?$/.test(e.closest("a").getAttribute("href") || "");
            cands.push({ e, score: (home ? 3 : 0) + (r.top < 140 ? 2 : 0) + (e.tagName === "svg" ? 1 : 0) + Math.min(r.width, 300) / 300 });
          });
          cands.sort((a, b) => b.score - a.score);
          for (const { e } of cands) {
            if (e.tagName.toLowerCase() === "svg") {
              const c = e.cloneNode(true);
              // Colors often come from the site's stylesheet, so copy them onto the shapes before taking the SVG away.
              const src = [e, ...e.querySelectorAll("*")], dst = [c, ...c.querySelectorAll("*")];
              src.forEach((n, k) => { const cs = getComputedStyle(n), d = dst[k]; if (!d || !d.setAttribute) return;
                ["fill", "stroke", "stroke-width", "opacity", "fill-opacity", "font-family", "font-weight"].forEach(pr => { const v = cs.getPropertyValue(pr); if (v) d.style.setProperty(pr, v); }); });
              if (!c.getAttribute("xmlns")) c.setAttribute("xmlns", "http://www.w3.org/2000/svg");
              const r = e.getBoundingClientRect();
              if (!c.getAttribute("viewBox")) c.setAttribute("viewBox", `0 0 ${Math.round(r.width)} ${Math.round(r.height)}`);
              c.querySelectorAll("use").forEach(u => { const id = (u.getAttribute("href") || u.getAttribute("xlink:href") || "").replace(/^#/, ""); const t = id && document.getElementById(id); if (t) u.replaceWith(t.cloneNode(true)); });
              const svg = c.outerHTML; if (svg.length > 80 && svg.length < 400000) return JSON.stringify({ kind: "svg", svg });
            } else {
              const src = abs(e.currentSrc || e.getAttribute("src") || ""); if (src && !src.startsWith("data:image/gif")) return JSON.stringify({ kind: "url", url: src });
            }
          }
          const icons = [...document.querySelectorAll("link[rel~='apple-touch-icon'], link[rel~='icon']")]
            .map(l => ({ url: abs(l.getAttribute("href")), size: parseInt((l.getAttribute("sizes") || "0").split("x")[0]) || (/apple/.test(l.rel) ? 180 : 16) }))
            .filter(i => i.url).sort((a, b) => b.size - a.size);
          if (icons.length && icons[0].size >= 64) return JSON.stringify({ kind: "url", url: icons[0].url });
          return JSON.stringify({ kind: "none" });
        })()
        """;

    private async Task TryLogoAsync(CoreWebView2 core)
    {
        var want = _logoFor;
        if (want is null) return;
        string Host(string u) { try { return new Uri(u).Host.Replace("www.", ""); } catch { return ""; } }
        if (Host(core.Source) != Host(want)) return; // only the tile's own site
        _logoFor = null;
        try
        {
            await Task.Delay(1500); // let the header finish drawing
            var json = JsonSerializer.Deserialize<string>(await core.ExecuteScriptAsync(FindLogoScript));
            if (json is null) return;
            using var doc = JsonDocument.Parse(json);
            var kind = doc.RootElement.GetProperty("kind").GetString();
            if (kind == "svg")
            {
                LogoFound?.Invoke(want, System.Text.Encoding.UTF8.GetBytes(doc.RootElement.GetProperty("svg").GetString()!), ".svg");
            }
            else if (kind == "url")
            {
                var url = doc.RootElement.GetProperty("url").GetString()!;
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Referrer = new Uri(core.Source);
                req.Headers.UserAgent.ParseAdd("Foreman");
                using var res = await Http.SendAsync(req);
                if (!res.IsSuccessStatusCode) { Log.Warn($"Site logo: {url} answered {(int)res.StatusCode}"); return; }
                var bytes = await res.Content.ReadAsByteArrayAsync();
                if (bytes.Length is < 100 or > 5_000_000) return;
                var type = res.Content.Headers.ContentType?.MediaType ?? "";
                var ext = type.Contains("svg") ? ".svg" : type.Contains("png") ? ".png" : type.Contains("jpeg") ? ".jpg" : type.Contains("webp") ? ".webp" : type.Contains("icon") ? ".ico" : Path.GetExtension(new Uri(url).AbsolutePath).ToLowerInvariant();
                if (ext is not (".svg" or ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif" or ".ico")) ext = ".png";
                LogoFound?.Invoke(want, bytes, ext);
            }
        }
        catch (Exception ex) { Log.Warn("Site logo: couldn't read it: " + ex.Message); }
    }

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
            if (e.IsSuccess) _ = TryLogoAsync(core);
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
