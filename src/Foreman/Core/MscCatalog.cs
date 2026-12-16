using System.IO.Compression;

namespace Foreman.Core;

/// <summary>
/// The MSC Big Book list (about 57,000 drills, taps and reamers) and its search. It lives here in the app,
/// not in the page, so opening Tooling never moves the whole list around: the page asks for one search
/// and gets back one page of results plus the filter counts. The filter values for each item are worked
/// out ahead of time by tools/build-catalog.js and stored in the list.
/// </summary>
public sealed class MscCatalog
{
    public static readonly string[] FacetKeys = { "brand", "material", "coating", "style", "angle", "taptype", "chamfer", "limit", "system", "size" };
    private static readonly Dictionary<string, string[]> KindOnly = new()
    {
        ["style"] = new[] { "drill", "other" }, ["angle"] = new[] { "drill" },
        ["taptype"] = new[] { "tap" }, ["chamfer"] = new[] { "tap" }, ["limit"] = new[] { "tap" },
    };

    public sealed record Item(string Kind, string Size, string Description, string MscNumber, string Brand, string Page, string KindClass, string Hay, string[] Facets);

    private readonly List<Item> _items;
    private MscCatalog(List<Item> items) => _items = items;
    public int Count => _items.Count;

    public static MscCatalog LoadEmbedded()
    {
        using var stream = typeof(MscCatalog).Assembly.GetManifestResourceStream("Foreman.msc-catalog.tsv.gz")!;
        using var gz = new GZipStream(stream, CompressionMode.Decompress);
        using var reader = new StreamReader(gz);
        var items = new List<Item>(60000);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            var f = line.Split('\t');
            if (f.Length < 6 + FacetKeys.Length) continue;
            var kc = KindClassOf(f[0]);
            items.Add(new Item(f[0], f[1], f[2], f[3], f[4], f[5], kc,
                $"{f[1]} {f[2]} {f[3]} {f[4]}".ToLowerInvariant(), f[6..(6 + FacetKeys.Length)]));
        }
        return new MscCatalog(items);
    }

    public static string KindClassOf(string kind) =>
        kind.Contains("drill", StringComparison.OrdinalIgnoreCase) ? "drill" : kind.Contains("tap", StringComparison.OrdinalIgnoreCase) ? "tap" : "other";

    public sealed record Result(int Total, List<object> Rows, Dictionary<string, List<object[]>> Counts);

    /// <summary>Every word of <paramref name="query"/> must match. Ticks within one filter mean "any of these";
    /// different filters must all match. Counts for each filter ignore that filter's own ticks, like on MSC's site.</summary>
    public Result Search(string query, string kind, Dictionary<string, HashSet<string>> filters, int limit)
    {
        var norm = System.Text.RegularExpressions.Regex.Replace(query.ToLowerInvariant(), @"(\d)\s*/\s*(\d)", "$1/$2").Trim();
        var words = norm.Length >= 2 ? norm.Split(' ', StringSplitOptions.RemoveEmptyEntries) : Array.Empty<string>();
        var want = string.IsNullOrEmpty(kind) ? "" : KindClassOf(kind);
        var active = filters.Where(p => p.Value.Count > 0)
            .Select(p => (Index: Array.IndexOf(FacetKeys, p.Key), Values: p.Value)).Where(p => p.Index >= 0).ToArray();
        var counts = FacetKeys.Select(_ => new Dictionary<string, int>()).ToArray();
        var hits = new List<Item>();

        foreach (var c in _items)
        {
            if (want.Length > 0 && c.KindClass != want) continue;
            var ok = true;
            foreach (var w in words) if (!c.Hay.Contains(w, StringComparison.Ordinal)) { ok = false; break; }
            if (!ok) continue;
            int fails = 0, failAt = -1;
            foreach (var (index, values) in active)
                if (!values.Contains(c.Facets[index])) { fails++; failAt = index; if (fails > 1) break; }
            if (fails == 0)
            {
                hits.Add(c);
                for (var k = 0; k < FacetKeys.Length; k++) if (c.Facets[k].Length > 0) Bump(counts[k], c.Facets[k]);
            }
            else if (fails == 1 && c.Facets[failAt].Length > 0) Bump(counts[failAt], c.Facets[failAt]);
        }

        var bare = words.Select(w => w.TrimStart('#')).ToHashSet();
        bool Exact(Item c) => bare.Contains(c.Size.ToLowerInvariant().TrimStart('#'));
        var ranked = bare.Count > 0 ? hits.Where(Exact).Concat(hits.Where(c => !Exact(c))) : hits;
        var rows = ranked.Take(Math.Clamp(limit, 1, 500))
            .Select(c => (object)new { c.Kind, c.Size, c.Description, c.MscNumber, c.Brand, c.Page }).ToList();
        var countLists = new Dictionary<string, List<object[]>>();
        for (var k = 0; k < FacetKeys.Length; k++)
        {
            if (KindOnly.TryGetValue(FacetKeys[k], out var kinds) && want.Length > 0 && !kinds.Contains(want)) continue;
            countLists[FacetKeys[k]] = counts[k].Select(p => new object[] { p.Key, p.Value }).ToList();
        }
        return new Result(hits.Count, rows, countLists);
    }

    private static void Bump(Dictionary<string, int> d, string key) => d[key] = d.TryGetValue(key, out var n) ? n + 1 : 1;
}
