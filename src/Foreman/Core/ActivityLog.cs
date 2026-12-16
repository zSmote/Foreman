using System.Text.Json;

namespace Foreman.Core;

/// <summary>A batch of changes someone else saved to the schedule, found by comparing it with the last copy Foreman saw.</summary>
public sealed record ActivityEvent(DateTime When, string Who, string File, List<string> Changes);

/// <summary>
/// The "Recent changes" list on Home. Each time the schedule file changes on the share, Foreman compares it with the
/// copy it saw last (kept on this PC, so this works across restarts) and writes down what changed and who saved it.
/// Changes saved from this Foreman aren't listed.
/// </summary>
public static class ActivityLog
{
    private const int MaxEvents = 60, MaxLines = 25;
    private static string LogPath => Path.Combine(SettingsStore.DefaultFolder, "activity.json");
    private static string SnapshotPath => Path.Combine(SettingsStore.DefaultFolder, "schedule-snapshot.json");
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    private sealed record Snapshot(string File, DateTime LastWrite, List<string> Columns, List<int> RowNumbers, List<string[]> Rows, List<string?[]> Fills);

    public static List<ActivityEvent> Load()
    {
        try { if (System.IO.File.Exists(LogPath)) return JsonSerializer.Deserialize<List<ActivityEvent>>(System.IO.File.ReadAllText(LogPath)) ?? new(); }
        catch { }
        return new();
    }

    public static void Clear() { try { System.IO.File.Delete(LogPath); } catch { } }

    /// <summary>Compares a freshly read schedule with the last one seen and records the differences. Returns true if something was added.</summary>
    public static bool Record(ScheduleData now, bool ownSave)
    {
        var snap = ToSnapshot(now);
        Snapshot? before = null;
        try { if (System.IO.File.Exists(SnapshotPath)) before = JsonSerializer.Deserialize<Snapshot>(System.IO.File.ReadAllText(SnapshotPath)); }
        catch { }
        var added = false;
        if (!ownSave && before is not null && string.Equals(before.File, snap.File, StringComparison.OrdinalIgnoreCase) && before.LastWrite != snap.LastWrite)
        {
            var lines = Diff(before, snap, now.Key);
            if (lines.Count > 0)
            {
                var log = Load();
                log.Insert(0, new ActivityEvent(snap.LastWrite, string.IsNullOrWhiteSpace(now.LastModifiedBy) ? "Someone" : now.LastModifiedBy!, Path.GetFileName(snap.File), lines));
                if (log.Count > MaxEvents) log.RemoveRange(MaxEvents, log.Count - MaxEvents);
                Directory.CreateDirectory(SettingsStore.DefaultFolder);
                System.IO.File.WriteAllText(LogPath, JsonSerializer.Serialize(log, Json));
                added = true;
            }
        }
        if (before is null || before.LastWrite != snap.LastWrite || !string.Equals(before.File, snap.File, StringComparison.OrdinalIgnoreCase))
        {
            Directory.CreateDirectory(SettingsStore.DefaultFolder);
            System.IO.File.WriteAllText(SnapshotPath, JsonSerializer.Serialize(snap, Json));
        }
        return added;
    }

    private static Snapshot ToSnapshot(ScheduleData d)
    {
        var cols = d.Table.Columns.Cast<System.Data.DataColumn>().Select(c => c.ColumnName).ToList();
        var rows = d.Table.Rows.Cast<System.Data.DataRow>().Select(r => r.ItemArray.Select(v => v as string ?? "").ToArray()).ToList();
        var fills = d.RowNumbers.Select(rn => Enumerable.Range(0, cols.Count).Select(c => d.Looks?.Get(rn, c)?.Fill).ToArray()).ToList();
        return new Snapshot(d.FilePath, d.FileLastWrite, cols, d.RowNumbers.ToList(), rows, fills);
    }

    private static List<string> Diff(Snapshot a, Snapshot b, IReadOnlyList<ColorKey> key)
    {
        var lines = new List<string>();
        int extra = 0;
        void Add(string line) { if (lines.Count < MaxLines) lines.Add(line); else extra++; }
        string ColName(int c) => c < b.Columns.Count ? (b.Columns[c].StartsWith("Column ") ? b.Columns[c] : b.Columns[c].Replace('\n', ' ')) : $"Column {c + 1}";
        string Label(string[] row, int rn) => row.Length > 0 && row[0].Length > 0 ? row[0] : $"Row {rn}";
        string ColorName(string? fill) =>
            fill is null ? "no color"
            : key.FirstOrDefault(k => string.Equals(k.Fill, fill, StringComparison.OrdinalIgnoreCase) && !k.Title)?.Text ?? "a new color";

        var oldByRow = new Dictionary<int, int>();
        for (int i = 0; i < a.RowNumbers.Count; i++) oldByRow[a.RowNumbers[i]] = i;
        var seen = new HashSet<int>();
        for (int i = 0; i < b.RowNumbers.Count; i++)
        {
            var rn = b.RowNumbers[i];
            var row = b.Rows[i];
            if (!oldByRow.TryGetValue(rn, out var j)) { Add($"Added {Label(row, rn)}: {string.Join(" · ", row.Skip(1).Where(v => v.Length > 0).Take(4))}"); continue; }
            seen.Add(rn);
            var old = a.Rows[j];
            for (int c = 0; c < Math.Min(row.Length, b.Columns.Count); c++)
            {
                var was = c < old.Length ? old[c] : "";
                var isNow = row[c];
                var fillWas = j < a.Fills.Count && c < a.Fills[j].Length ? a.Fills[j][c] : null;
                var fillNow = i < b.Fills.Count && c < b.Fills[i].Length ? b.Fills[i][c] : null;
                var who = Label(row, rn);
                if (was != isNow)
                {
                    if (was.Length == 0) Add($"{who} · {ColName(c)}: {isNow}");
                    else if (isNow.Length == 0) Add($"{who} · {ColName(c)}: cleared (was {was})");
                    else Add($"{who} · {ColName(c)}: {was} → {isNow}");
                }
                else if (!string.Equals(fillWas, fillNow, StringComparison.OrdinalIgnoreCase) && isNow.Length > 0)
                    Add($"{who} · {ColName(c)} {isNow} is now {ColorName(fillNow)}");
            }
        }
        foreach (var (rn, j) in oldByRow)
            if (!seen.Contains(rn)) Add($"Removed {Label(a.Rows[j], rn)}");
        if (extra > 0) lines.Add($"…and {extra} more change{(extra == 1 ? "" : "s")}");
        return lines;
    }
}
