using System.Text.Json;

namespace Foreman.Core;

/// <summary>One thing the shop orders: shop rags, gloves, coolant, inserts… with where it comes from and its part number there.</summary>
public sealed class Supply
{
    public string Name { get; set; } = "";
    public string PartNumber { get; set; } = "";
    /// <summary>The website it's ordered from, by name (matches a Tooling tile when there is one, e.g. "MSC Direct").</summary>
    public string Website { get; set; } = "";
    /// <summary>The product page, so it can be opened straight from the list.</summary>
    public string Url { get; set; } = "";
    public string Category { get; set; } = "";
    /// <summary>How it's usually ordered, e.g. "2 boxes" or "Case of 12".</summary>
    public string OrderQty { get; set; } = "";
    public string Price { get; set; } = "";
    public string Notes { get; set; } = "";
    public int TimesOrdered { get; set; }
    public string LastOrdered { get; set; } = "";
}

/// <summary>Keeps the shop supplies list in supplies.json inside Foreman's data folder, next to the parts list.</summary>
public sealed class SuppliesStore(string folder)
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public string FilePath => Path.Combine(folder, "supplies.json");

    public List<Supply> Load()
    {
        if (!File.Exists(FilePath)) return new List<Supply>();
        return JsonSerializer.Deserialize<List<Supply>>(File.ReadAllText(FilePath)) ?? new List<Supply>();
    }

    public void Save(IEnumerable<Supply> supplies)
    {
        Directory.CreateDirectory(folder);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(supplies.ToList(), Json));
        if (File.Exists(FilePath)) File.Copy(FilePath, FilePath + ".bak", overwrite: true);
        File.Move(tmp, FilePath, overwrite: true);
    }
}
