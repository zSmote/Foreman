using System.Text.Json;

namespace Foreman.Core;

/// <summary>A drill bit or tap the shop orders from MSC.</summary>
public sealed class Tool
{
    /// <summary>"Drill", "Tap", or anything else the shop orders the same way (reamers, end mills…).</summary>
    public string Kind { get; set; } = "Drill";
    /// <summary>Size as the shop says it: #7, 1/4", 0.201, 1/4-20, M6x1.0…</summary>
    public string Size { get; set; } = "";
    public string Description { get; set; } = "";
    /// <summary>MSC's item number, e.g. 01234567.</summary>
    public string MscNumber { get; set; } = "";
    public string Brand { get; set; } = "";
    public string Price { get; set; } = "";
    public string InStock { get; set; } = "";
    /// <summary>Reorder when stock falls to this many.</summary>
    public string ReorderAt { get; set; } = "";
    /// <summary>How many are on the current order list (0 = not on it).</summary>
    public int OnOrderList { get; set; }
    public int TimesOrdered { get; set; }
    public string LastOrdered { get; set; } = "";
}

/// <summary>Keeps the tooling list in tooling.json inside the app's data folder.</summary>
public sealed class ToolsStore(string folder)
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public string FilePath => Path.Combine(folder, "tooling.json");

    public List<Tool> Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<List<Tool>>(File.ReadAllText(FilePath)) ?? new();
        }
        catch (Exception ex) { Log.Error("Tooling: couldn't read the tooling list", ex); }
        return new();
    }

    public void Save(IEnumerable<Tool> tools)
    {
        Directory.CreateDirectory(folder);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(tools.ToList(), Json));
        if (File.Exists(FilePath)) File.Copy(FilePath, FilePath + ".bak", overwrite: true);
        File.Move(tmp, FilePath, overwrite: true);
    }
}
