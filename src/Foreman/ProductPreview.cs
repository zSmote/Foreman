using System.Text.Json;
using System.Text.Json.Nodes;
using Foreman.Core;
using Microsoft.Web.WebView2.Core;

namespace Foreman;

/// <summary>
/// Shows a quick preview of one MSC product when you click it in Tooling. It opens that one product page
/// in a hidden Edge (WebView2) browser, the same as you opening it yourself, and reads the picture, name,
/// price and specs off the page. One page per click, nothing in the background. If MSC shows a check
/// page or something unexpected, the preview says so and offers the full page instead.
/// </summary>
public sealed class ProductPreview
{
    private readonly Control _owner;
    private readonly CoreWebView2Environment _env;
    private CoreWebView2Controller? _controller;
    private readonly SemaphoreSlim _busy = new(1, 1);
    private readonly Dictionary<string, JsonNode> _cache = new();

    public ProductPreview(Control owner, CoreWebView2Environment env)
    {
        _owner = owner;
        _env = env;
    }

    public static string ProductUrl(string item) =>
        "https://www.mscdirect.com/product/details/" + Uri.EscapeDataString(new string(item.Where(char.IsLetterOrDigit).ToArray()));

    /// <summary>Returns { ok, name, image, price, availability, brand, description, specs[[k,v]], url } or ok=false with a reason.</summary>
    public async Task<JsonNode> LoadAsync(string item)
    {
        if (_cache.TryGetValue(item, out var hit)) return hit;
        await _busy.WaitAsync();
        try
        {
            var url = ProductUrl(item);
            if (_controller is null)
            {
                _controller = await _env.CreateCoreWebView2ControllerAsync(_owner.Handle);
                _controller.IsVisible = false;
                _controller.Bounds = new Rectangle(0, 0, 1280, 900);
                _controller.CoreWebView2.Settings.AreDevToolsEnabled = false;
                _controller.CoreWebView2.NewWindowRequested += (_, e) => e.Handled = true;
            }
            var web = _controller.CoreWebView2;
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Handler(object? s, CoreWebView2NavigationCompletedEventArgs e) => done.TrySetResult(e.IsSuccess);
            web.NavigationCompleted += Handler;
            try
            {
                web.Navigate(url);
                if (await Task.WhenAny(done.Task, Task.Delay(TimeSpan.FromSeconds(25))) != done.Task)
                    return Fail(url, "MSC's page took too long to open.");
            }
            finally { web.NavigationCompleted -= Handler; }

            // Product pages often fill in prices and pictures a moment after loading, so look a few times.
            JsonNode? best = null;
            for (var attempt = 0; attempt < 8; attempt++)
            {
                var raw = await web.ExecuteScriptAsync(ReadScript);
                var json = JsonSerializer.Deserialize<string>(raw);
                var node = string.IsNullOrEmpty(json) ? null : JsonNode.Parse(json);
                if (node is not null)
                {
                    best = node;
                    if (!string.IsNullOrEmpty((string?)node["name"]) && !string.IsNullOrEmpty((string?)node["image"]) && !string.IsNullOrEmpty((string?)node["price"])) break;
                }
                await Task.Delay(750);
            }
            if (best is null || string.IsNullOrEmpty((string?)best["name"]))
            {
                Log.Warn($"MSC preview: nothing readable on {url} (title: {web.DocumentTitle})");
                return Fail(url, "MSC's page didn't show a product Foreman could read. It may be asking for a check, so open the full page.");
            }
            best["ok"] = true;
            best["url"] = url;
            Log.Info($"MSC preview: {item} read ({(string?)best["name"]})");
            _cache[item] = best;
            return best;
        }
        catch (Exception ex)
        {
            Log.Error($"MSC preview: {item} failed", ex);
            return Fail(ProductUrl(item), "Couldn't load MSC's page: " + ex.Message);
        }
        finally
        {
            _busy.Release();
        }
    }

    private static JsonNode Fail(string url, string reason) => new JsonObject { ["ok"] = false, ["reason"] = reason, ["url"] = url };

    // Reads the standard product details most stores publish for search engines (JSON-LD and Open Graph),
    // then falls back to what's visible on the page.
    private const string ReadScript = """
(() => {
  const out = { name: "", image: "", price: "", availability: "", brand: "", description: "", specs: [] };
  const meta = n => { const m = document.querySelector(`meta[property="${n}"],meta[name="${n}"]`); return m ? (m.content || "").trim() : ""; };
  const walk = (o, f) => { if (!o || typeof o !== "object") return; if (Array.isArray(o)) { o.forEach(x => walk(x, f)); return; } f(o); if (o["@graph"]) walk(o["@graph"], f); };
  document.querySelectorAll('script[type="application/ld+json"]').forEach(s => {
    try { walk(JSON.parse(s.textContent), o => {
      const t = [].concat(o["@type"] || []).join(" ");
      if (!/Product/i.test(t)) return;
      out.name = out.name || o.name || "";
      const img = [].concat(o.image || [])[0]; out.image = out.image || (typeof img === "string" ? img : img && img.url) || "";
      out.description = out.description || o.description || "";
      out.brand = out.brand || (typeof o.brand === "string" ? o.brand : o.brand && o.brand.name) || "";
      const offer = [].concat(o.offers || [])[0];
      if (offer) { const p = offer.price || offer.lowPrice || (offer.priceSpecification && offer.priceSpecification.price); if (p) out.price = out.price || ("$" + Number(p).toFixed(2)); if (offer.availability) out.availability = String(offer.availability).replace(/^.*\//, "").replace(/([a-z])([A-Z])/g, "$1 $2"); }
      [].concat(o.additionalProperty || []).forEach(p => { if (p && p.name && p.value != null && out.specs.length < 14) out.specs.push([String(p.name), String(p.value)]); });
    }); } catch (e) {}
  });
  out.name = out.name || meta("og:title") || (document.querySelector("h1") || {}).innerText || "";
  out.image = out.image || meta("og:image");
  out.description = out.description || meta("og:description") || meta("description");
  if (!out.price) { const p = meta("product:price:amount") || meta("og:price:amount"); if (p) out.price = "$" + p; }
  if (!out.price) {
    const el = [...document.querySelectorAll('[class*="price" i],[id*="price" i],[data-testid*="price" i]')].find(e => /\$\s?\d/.test(e.innerText || "") && (e.innerText || "").length < 40);
    if (el) out.price = (el.innerText.match(/\$\s?[\d,]+(\.\d{2})?/) || [""])[0];
  }
  if (!out.image) { const im = [...document.images].filter(i => i.naturalWidth >= 200).sort((a, b) => b.naturalWidth * b.naturalHeight - a.naturalWidth * a.naturalHeight)[0]; if (im) out.image = im.currentSrc || im.src; }
  if (out.specs.length < 3) {
    const rows = [...document.querySelectorAll("table tr")].map(r => [...r.children].map(c => c.innerText.trim())).filter(c => c.length === 2 && c[0] && c[1] && c[0].length < 40 && c[1].length < 80);
    const dl = [...document.querySelectorAll("dt")].map(dt => [dt.innerText.trim(), (dt.nextElementSibling && dt.nextElementSibling.tagName === "DD" ? dt.nextElementSibling.innerText.trim() : "")]).filter(c => c[0] && c[1] && c[1].length < 80);
    out.specs = out.specs.concat(rows, dl).slice(0, 14);
  }
  if (/access denied|captcha|are you a robot|verify you are human|attention required/i.test(document.title + " " + out.name)) out.name = "";
  out.name = String(out.name).trim().slice(0, 200);
  out.description = String(out.description).trim().slice(0, 400);
  return JSON.stringify(out);
})()
""";
}
