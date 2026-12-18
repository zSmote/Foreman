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

    // Runs in the page. Reads the product shown: its name, the site's item number, the maker's part number,
    // price and picture. Shopping sites describe their products for search engines (JSON-LD and meta tags),
    // so that's read first; the visible labels ("MSC #", "Mfr Part #", "Item #") fill any gaps.
    internal const string ProductScript = """
        (() => {
          const abs = u => { if (!u) return ""; try { return new URL(u, location.href).href; } catch { return ""; } };
          const clean = v => String(v ?? "").replace(/\s+/g, " ").trim();
          const out = { url: location.href, host: location.hostname.replace(/^www\./, ""), name: "", sku: "", mpn: "", price: "", image: "", brand: "" };
          const products = [];
          const walk = n => { if (!n || typeof n !== "object") return; if (Array.isArray(n)) return n.forEach(walk);
            const t = [].concat(n["@type"] || []).join(" "); if (/Product/i.test(t)) products.push(n); if (n["@graph"]) walk(n["@graph"]); };
          document.querySelectorAll('script[type="application/ld+json"]').forEach(s => { try { walk(JSON.parse(s.textContent)); } catch { } });
          const p = products[0];
          if (p) {
            out.name = clean(p.name); out.sku = clean(p.sku || p.productID); out.mpn = clean(p.mpn);
            const offer = [].concat(p.offers || [])[0] || {}; out.price = clean(offer.price || offer.lowPrice || (offer.priceSpecification || {}).price);
            const img = [].concat(p.image || [])[0]; out.image = abs(typeof img === "object" && img ? img.url || img.contentUrl : img || "");
            out.brand = clean(typeof p.brand === "object" && p.brand ? p.brand.name : p.brand);
          }
          const meta = sel => { const e = document.querySelector(sel); return e ? clean(e.getAttribute("content") || e.textContent) : ""; };
          out.name = out.name || meta('meta[property="og:title"]') || clean((document.querySelector("h1") || {}).textContent) || clean(document.title);
          out.image = out.image || abs(meta('meta[property="og:image"]'));
          out.price = out.price || meta('meta[property="product:price:amount"]') || meta('[itemprop="price"]');
          out.sku = out.sku || meta('[itemprop="sku"]');
          out.mpn = out.mpn || meta('[itemprop="mpn"]');
          const text = (document.body ? document.body.innerText : "").slice(0, 200000);
          const grab = re => { const m = text.match(re); return m ? clean(m[m.length - 1]) : ""; };
          const site = grab(/\bMSC\s*(?:Part\s*)?(?:#|No\.?|Number)\s*:?\s*([0-9][0-9-]{5,12})/i) ||
                       grab(/\b(?:Item|Catalog|Cat\.?|Order|Product|Part|SKU)\s*(?:#|No\.?|Number)\s*:?\s*([A-Z0-9][A-Z0-9.\/-]{2,24})/i);
          const mfr = grab(/\b(?:Mfr\.?|Manufacturer(?:'s)?|MFG)\s*(?:Part\s*)?(?:#|No\.?|Number)\s*:?\s*([A-Z0-9][A-Z0-9.\/-]{1,30})/i);
          if (site) out.sku = site;
          out.mpn = out.mpn || mfr;
          if (!out.price) { const pe = document.querySelector('[class*="price" i]'); const m = pe && pe.textContent.match(/\$\s*([0-9][0-9,]*\.?[0-9]{0,2})/); if (m) out.price = m[1]; }
          out.price = out.price.replace(/[^0-9.]/g, "");
          if (out.name.length > 200) out.name = out.name.slice(0, 200);
          return JSON.stringify(out);
        })()
        """;

    /// <summary>What the product page that's open says about the product, as JSON, or null when nothing is open.</summary>
    public async Task<string?> ReadProductAsync()
    {
        var core = _web?.CoreWebView2;
        if (core is null || core.Source is null or "about:blank") return null;
        return JsonSerializer.Deserialize<string>(await core.ExecuteScriptAsync(ProductScript));
    }

    /// <summary>The address of the page that's open, used as the referrer when downloading its product picture.</summary>
    public string? CurrentUrl => _web?.CoreWebView2?.Source;

    /// <summary>Downloads a picture the way the page itself would, or returns null.</summary>
    public static async Task<(byte[] Bytes, string Ext)?> DownloadPictureAsync(string url, string? referrer)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            if (Uri.TryCreate(referrer, UriKind.Absolute, out var r)) req.Headers.Referrer = r;
            req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) Foreman");
            using var res = await Http.SendAsync(req);
            if (!res.IsSuccessStatusCode) { Log.Warn($"Web picture: {url} answered {(int)res.StatusCode}"); return null; }
            var bytes = await res.Content.ReadAsByteArrayAsync();
            if (bytes.Length is < 200 or > 15_000_000) return null;
            var type = res.Content.Headers.ContentType?.MediaType ?? "";
            var ext = type.Contains("png") ? ".png" : type.Contains("webp") ? ".webp" : type.Contains("gif") ? ".gif" : type.Contains("jpeg") || type.Contains("jpg") ? ".jpg" : "";
            if (ext == "") { ext = Path.GetExtension(new Uri(url).AbsolutePath).ToLowerInvariant(); if (ext is not (".png" or ".jpg" or ".jpeg" or ".webp" or ".gif")) ext = ".jpg"; }
            return (bytes, ext);
        }
        catch (Exception ex) { Log.Warn("Web picture: couldn't download it: " + ex.Message); return null; }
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
