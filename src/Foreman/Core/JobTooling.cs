using System.Text.Json;

namespace Foreman.Core;

/// <summary>The tools a job needs, so they can be reordered by typing the job number instead of hunting for part numbers.</summary>
public sealed class JobTools
{
    public string Job { get; set; } = "";
    /// <summary>What the job is, e.g. the part it makes. Optional.</summary>
    public string Description { get; set; } = "";
    public List<JobTool> Tools { get; set; } = new();
}

public sealed class JobTool
{
    public string Name { get; set; } = "";
    /// <summary>The website's item number, e.g. the MSC #.</summary>
    public string PartNumber { get; set; } = "";
    /// <summary>The maker's part number, when it's known.</summary>
    public string MfrNumber { get; set; } = "";
    public string Website { get; set; } = "";
    public string Url { get; set; } = "";
    /// <summary>How many the job uses or usually orders.</summary>
    public string Qty { get; set; } = "";
    public string Notes { get; set; } = "";
    /// <summary>Small product picture, saved in the data folder's images folder like the parts pictures.</summary>
    public string Picture { get; set; } = "";
    /// <summary>Added from an EstiTrack PO, so the name is the PO's description. Foreman swaps it for MSC's product title when it looks the item up.</summary>
    public bool FromPo { get; set; }
}

/// <summary>Keeps the job tooling list in jobtooling.json inside Foreman's data folder, next to the parts and supplies lists.</summary>
public sealed class JobToolingStore(string folder)
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public string FilePath => Path.Combine(folder, "jobtooling.json");

    public List<JobTools> Load()
    {
        if (!File.Exists(FilePath)) return new List<JobTools>();
        return JsonSerializer.Deserialize<List<JobTools>>(File.ReadAllText(FilePath)) ?? new List<JobTools>();
    }

    public void Save(IEnumerable<JobTools> jobs)
    {
        Directory.CreateDirectory(folder);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(jobs.ToList(), Json));
        if (File.Exists(FilePath)) File.Copy(FilePath, FilePath + ".bak", overwrite: true);
        File.Move(tmp, FilePath, overwrite: true);
    }
}
