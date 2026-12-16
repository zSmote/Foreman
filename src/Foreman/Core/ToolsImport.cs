namespace Foreman.Core;

/// <summary>
/// Adds drill bits and taps from a CSV or Excel-saved list, such as the item file MSC sends for a hosted catalog.
/// Columns are found by their headings; items already in the list (same MSC #) only get their blanks filled in.
/// </summary>
public static class ToolsImport
{
    public static PartsImport.Result Merge(List<Tool> tools, TextReader csv)
    {
        var rows = PartsImport.ReadCsv(csv).ToList();
        if (rows.Count == 0) return new(0, 0, 0);
        var head = rows[0].Select(h => h.Trim().ToLowerInvariant()).ToList();
        int Col(params string[] words) => head.FindIndex(h => words.Any(w => h.Contains(w)));
        int msc = Col("msc", "item #", "item number", "item no", "edp", "part #", "part number");
        int desc = Col("desc", "name", "title");
        int size = Col("size", "diameter", "thread");
        int brand = Col("brand", "manufacturer", "mfr");
        int price = Col("price", "cost");
        int kind = Col("type", "kind", "category");
        int stock = Col("stock", "on hand", "qty");
        if (msc < 0 && desc < 0) throw new InvalidDataException("Couldn't find an MSC item # or description column in that file.");

        int added = 0, updated = 0, skipped = 0;
        foreach (var r in rows.Skip(1))
        {
            string Get(int i) => i >= 0 && i < r.Count ? r[i].Trim() : "";
            var number = Get(msc);
            var d = Get(desc);
            if (number.Length == 0 && d.Length == 0) { skipped++; continue; }
            var k = Get(kind);
            if (k.Length == 0) k = d.Contains("tap", StringComparison.OrdinalIgnoreCase) ? "Tap" : d.Contains("drill", StringComparison.OrdinalIgnoreCase) ? "Drill" : "Other";
            else k = k.Contains("tap", StringComparison.OrdinalIgnoreCase) ? "Tap" : k.Contains("drill", StringComparison.OrdinalIgnoreCase) ? "Drill" : k;

            var existing = number.Length > 0 ? tools.FirstOrDefault(t => string.Equals(t.MscNumber, number, StringComparison.OrdinalIgnoreCase)) : null;
            if (existing is null)
            {
                tools.Add(new Tool { Kind = k, MscNumber = number, Description = d, Size = Get(size), Brand = Get(brand), Price = Get(price), InStock = Get(stock) });
                added++;
                continue;
            }
            bool changed = false;
            void Fill(Func<string> get, Action<string> set, string value) { if (get().Length == 0 && value.Length > 0) { set(value); changed = true; } }
            Fill(() => existing.Description, v => existing.Description = v, d);
            Fill(() => existing.Size, v => existing.Size = v, Get(size));
            Fill(() => existing.Brand, v => existing.Brand = v, Get(brand));
            Fill(() => existing.Price, v => existing.Price = v, Get(price));
            if (changed) updated++; else skipped++;
        }
        return new(added, updated, skipped);
    }
}
