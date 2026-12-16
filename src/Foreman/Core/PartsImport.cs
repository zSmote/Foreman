using System.Globalization;
using System.Text;

namespace Foreman.Core;

/// <summary>Reads a parts list from CSV (Part #, Description, and optionally In stock and Price) and merges it in.</summary>
public static class PartsImport
{
    public sealed record Result(int Added, int Updated, int Skipped);

    /// <param name="savePicture">For a catalog pack: takes the picture file named in the CSV, stores it, and returns the
    /// path to keep on the part (or null if the file isn't there).</param>
    public static Result Merge(List<Part> parts, TextReader csv, Func<string, string?>? savePicture = null)
    {
        var rows = ReadCsv(csv).ToList();
        if (rows.Count == 0) return new(0, 0, 0);

        // Find the columns by their headings when there is a heading row, otherwise assume Part #, Description.
        var header = rows[0].Select(h => h.Trim().ToLowerInvariant()).ToList();
        int Col(params string[] names) => header.FindIndex(h => names.Any(n => h.Contains(n)));
        int partCol = Col("part", "item", "number"), descCol = Col("desc"), stockCol = Col("stock", "on hand", "qty"), priceCol = Col("price", "cost"), picCol = Col("picture", "image", "photo");
        var hasHeader = partCol >= 0;
        if (!hasHeader) { partCol = 0; descCol = 1; }

        var byNumber = parts.ToDictionary(p => p.PartNumber.Trim(), StringComparer.OrdinalIgnoreCase);
        int added = 0, updated = 0, skipped = 0;
        foreach (var row in rows.Skip(hasHeader ? 1 : 0))
        {
            string Get(int i) => i >= 0 && i < row.Count ? row[i].Trim() : "";
            var number = Get(partCol);
            if (number.Length == 0) { skipped++; continue; }

            if (byNumber.TryGetValue(number, out var existing))
            {
                // Only fill in blanks, so nothing you typed is overwritten.
                var changed = false;
                if (existing.Description.Length == 0 && Get(descCol).Length > 0) { existing.Description = Get(descCol); changed = true; }
                if (existing.InStock.Length == 0 && Get(stockCol).Length > 0) { existing.InStock = Get(stockCol); changed = true; }
                if (existing.Price.Length == 0 && Get(priceCol).Length > 0) { existing.Price = Get(priceCol); changed = true; }
                if (existing.Picture.Length == 0 && Get(picCol).Length > 0 && savePicture?.Invoke(Get(picCol)) is { } pic) { existing.Picture = pic; changed = true; }
                if (changed) updated++; else skipped++;
                continue;
            }

            var part = new Part { PartNumber = number, Description = Get(descCol), InStock = Get(stockCol), Price = Get(priceCol) };
            if (Get(picCol).Length > 0 && savePicture?.Invoke(Get(picCol)) is { } newPic) part.Picture = newPic;
            parts.Add(part);
            byNumber[number] = part;
            added++;
        }
        parts.Sort((a, b) => NaturalCompare(a.PartNumber, b.PartNumber));
        return new(added, updated, skipped);
    }

    private static int NaturalCompare(string a, string b) =>
        string.Compare(a, b, CultureInfo.InvariantCulture, CompareOptions.IgnoreCase | CompareOptions.NumericOrdering);

    internal static IEnumerable<List<string>> ReadCsv(TextReader reader)
    {
        var row = new List<string>();
        var field = new StringBuilder();
        bool quoted = false, any = false;
        int c;
        while ((c = reader.Read()) != -1)
        {
            var ch = (char)c;
            any = true;
            if (quoted)
            {
                if (ch == '"')
                {
                    if (reader.Peek() == '"') { field.Append('"'); reader.Read(); }
                    else quoted = false;
                }
                else field.Append(ch);
            }
            else if (ch == '"') quoted = true;
            else if (ch == ',') { row.Add(field.ToString()); field.Clear(); }
            else if (ch == '\n')
            {
                row.Add(field.ToString()); field.Clear();
                if (row.Any(f => f.Length > 0)) yield return row;
                row = new List<string>(); any = false;
            }
            else if (ch != '\r') field.Append(ch);
        }
        if (any) { row.Add(field.ToString()); if (row.Any(f => f.Length > 0)) yield return row; }
    }
}
