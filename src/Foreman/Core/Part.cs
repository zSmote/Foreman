using System.ComponentModel;
using System.Text.Json;

namespace Foreman.Core;

/// <summary>
/// One Davenport machine part. These fields are a starting point and are easy to change:
/// add a property here and it shows up in the grid and the edit window.
/// </summary>
public sealed class Part
{
    [DisplayName("Part #")] public string PartNumber { get; set; } = "";
    [DisplayName("Description")] public string Description { get; set; } = "";
    [DisplayName("In stock")] public string InStock { get; set; } = "";
    [DisplayName("Price")] public string Price { get; set; } = "";
    /// <summary>Picture file, relative to the data folder (e.g. images/ab12cd.jpg).</summary>
    [DisplayName("Picture")] public string Picture { get; set; } = "";
    [DisplayName("Times ordered")] public int TimesOrdered { get; set; }
    [DisplayName("Last ordered")] public string LastOrdered { get; set; } = "";

    public Part Clone() => (Part)MemberwiseClone();

    /// <summary>True if any field contains the text (case-insensitive).</summary>
    public bool Matches(string text) =>
        typeof(Part).GetProperties()
            .Where(p => p.PropertyType == typeof(string))
            .Any(p => ((string?)p.GetValue(this) ?? "").Contains(text, StringComparison.OrdinalIgnoreCase));
}

/// <summary>Keeps the parts list in parts.json inside the app's data folder.</summary>
public sealed class PartsStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public PartsStore(string folder) => Folder = folder;

    public string Folder { get; }
    public string FilePath => Path.Combine(Folder, "parts.json");

    public List<Part> Load()
    {
        if (!File.Exists(FilePath)) return new List<Part>();
        return JsonSerializer.Deserialize<List<Part>>(File.ReadAllText(FilePath)) ?? new List<Part>();
    }

    public void Save(IEnumerable<Part> parts)
    {
        Directory.CreateDirectory(Folder);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(parts.ToList(), Json));
        if (File.Exists(FilePath)) File.Copy(FilePath, FilePath + ".bak", overwrite: true);
        File.Move(tmp, FilePath, overwrite: true);
    }
}
