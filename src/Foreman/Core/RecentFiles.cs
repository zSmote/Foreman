using System.Text.Json;

namespace Foreman.Core;

public sealed record RecentFile(string Name, string Where, bool IsFolder, string Path, DateTime OpenedAt);

/// <summary>The last few prints and layouts opened, kept in %APPDATA%\Foreman\recent.json.</summary>
public static class RecentFiles
{
    private const int Max = 15;
    private static string FilePath => System.IO.Path.Combine(SettingsStore.DefaultFolder, "recent.json");

    public static List<RecentFile> Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<List<RecentFile>>(File.ReadAllText(FilePath)) ?? new();
        }
        catch { /* start fresh if the file is damaged */ }
        return new();
    }

    public static List<RecentFile> Add(RecentFile item)
    {
        var list = Load();
        list.RemoveAll(r => string.Equals(r.Path, item.Path, StringComparison.OrdinalIgnoreCase));
        list.Insert(0, item);
        if (list.Count > Max) list.RemoveRange(Max, list.Count - Max);
        Save(list);
        return list;
    }

    public static void Save(List<RecentFile> list)
    {
        Directory.CreateDirectory(SettingsStore.DefaultFolder);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(list));
    }

    public static string When(DateTime t)
    {
        if (t.Date == DateTime.Today) return "Today " + t.ToString("t");
        if (t.Date == DateTime.Today.AddDays(-1)) return "Yesterday " + t.ToString("t");
        return t.ToString("g");
    }
}
