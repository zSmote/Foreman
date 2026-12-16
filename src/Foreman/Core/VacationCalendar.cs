using System.Globalization;
using ExcelDataReader;

namespace Foreman.Core;

/// <summary>One line written under a day (or in the month's Notes box): Excel row number, column (0 = A) and the text.</summary>
public sealed record VacationLine(int Row, int Column, string Text);

/// <summary>One day box on the month sheet. The date sits in <see cref="Row"/>; the lines under it are where people write who's out.</summary>
public sealed class VacationDay
{
    public required DateTime Date { get; init; }
    public required int Row { get; init; }
    public required int Column { get; init; }
    public string Holiday { get; init; } = "";

    /// <summary>The Excel rows under the date, one per line in the box, whether or not anything is written there.</summary>
    public required IReadOnlyList<int> SlotRows { get; init; }

    public required IReadOnlyList<VacationLine> Lines { get; init; }
}

/// <summary>The month shown in the Vacation section, read from one sheet of the shop's vacation calendar workbook.</summary>
public sealed class VacationMonth
{
    public required string FilePath { get; init; }
    public required string SheetName { get; init; }
    public required int Year { get; init; }
    public required int Month { get; init; }
    public required IReadOnlyList<VacationDay> Days { get; init; }

    /// <summary>The empty boxes after the last day (WinCalendar labels them "Notes:"). Each one has its column and rows.</summary>
    public required IReadOnlyList<VacationDay> NoteBoxes { get; init; }

    public required DateTime FileLastWrite { get; init; }
    public DateTime LoadedAt { get; init; } = DateTime.Now;
    public string? LastModifiedBy { get; init; }

    /// <summary>Other sheets in the file that are also this month (the shop's file has had copies). Shown so nobody wonders which one Foreman read.</summary>
    public IReadOnlyList<string> SameMonthSheets { get; init; } = Array.Empty<string>();
}

/// <summary>
/// Reads the shop's vacation calendar: a workbook with one sheet per month, laid out like a wall calendar
/// (WinCalendar's monthly template). Each week is a row of dates, Sunday to Saturday, with a few blank lines
/// under every date where people write who's out. Foreman reads it the same careful way as the schedule:
/// the file is copied into memory with sharing that lets Excel and everyone else keep it open and keep saving.
/// </summary>
public static class VacationReader
{
    private static readonly string[] Weekdays = { "sunday", "monday", "tuesday", "wednesday", "thursday", "friday", "saturday" };

    public static VacationMonth Load(string path, DateTime month)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new InvalidOperationException("No vacation calendar is set. Pick it on the Configuration tab.");
        if (!File.Exists(path))
            throw new FileNotFoundException($"Can't find the vacation calendar:\n{path}\n\nCheck the file on the Configuration tab and that the network drive is connected.");

        var buffer = new MemoryStream();
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            fs.CopyTo(buffer);
        return Load(buffer.ToArray(), path, month);
    }

    /// <summary>Reads the sheet for <paramref name="month"/> from bytes already in memory.</summary>
    public static VacationMonth Load(byte[] bytes, string path, DateTime month, string? sheetName = null)
    {
        var parsed = new List<(string Name, Parsed Sheet)>();
        foreach (var (name, grid) in ReadSheets(bytes))
        {
            if (sheetName is not null && !string.Equals(name, sheetName, StringComparison.OrdinalIgnoreCase)) continue;
            var p = Parse(grid);
            if (p is not null && p.Year == month.Year && p.Month == month.Month) parsed.Add((name, p));
        }
        if (parsed.Count == 0)
            throw new InvalidOperationException(sheetName is not null
                ? $"The sheet \"{sheetName}\" isn't in the vacation calendar any more."
                : $"The vacation calendar has no sheet for {month:MMMM yyyy}. Add the month in Excel, or pick the right file in Configuration.");

        // The shop's file has had two sheets for the same month. Use the one Excel opens on if it's one of them,
        // otherwise the one with the most written in it.
        var active = ScheduleWriter.CanEdit(path) ? ActiveSheet(bytes) : null;
        var pick = parsed.FirstOrDefault(p => string.Equals(p.Name, active, StringComparison.OrdinalIgnoreCase));
        if (pick.Sheet is null) pick = parsed.OrderByDescending(p => p.Sheet.Days.Sum(d => d.Lines.Count) + p.Sheet.Notes.Sum(n => n.Lines.Count)).First();

        return new VacationMonth
        {
            FilePath = path,
            SheetName = pick.Name,
            Year = month.Year,
            Month = month.Month,
            Days = pick.Sheet.Days,
            NoteBoxes = pick.Sheet.Notes,
            FileLastWrite = File.Exists(path) ? File.GetLastWriteTime(path) : DateTime.MinValue,
            LastModifiedBy = LastSavedBy(bytes, path),
            SameMonthSheets = parsed.Where(p => p.Name != pick.Name).Select(p => p.Name).ToList(),
        };
    }

    /// <summary>The text of every cell on one sheet, by Excel row number and column, as Foreman shows it. Used to check for someone else's changes before saving.</summary>
    public static Dictionary<(int Row, int Column), string> CellTexts(byte[] bytes, string sheetName)
    {
        var texts = new Dictionary<(int, int), string>();
        foreach (var (name, grid) in ReadSheets(bytes))
        {
            if (!string.Equals(name, sheetName, StringComparison.OrdinalIgnoreCase)) continue;
            for (int r = 0; r < grid.Count; r++)
                for (int c = 0; c < grid[r].Length; c++)
                    if (Text(grid[r][c]) is { Length: > 0 } t) texts[(r + 1, c)] = t;
            break;
        }
        return texts;
    }

    // ---------- Reading ----------

    private sealed record Parsed(int Year, int Month, List<VacationDay> Days, List<VacationDay> Notes);

    private static IEnumerable<(string Name, List<object?[]> Grid)> ReadSheets(byte[] bytes)
    {
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        var sheets = new List<(string, List<object?[]>)>();
        using var reader = ExcelReaderFactory.CreateReader(new MemoryStream(bytes));
        do
        {
            var rows = new List<object?[]>();
            while (reader.Read())
            {
                var row = new object?[reader.FieldCount];
                for (int c = 0; c < row.Length; c++)
                {
                    var v = reader.GetValue(c);
                    row[c] = v is DBNull ? null : v;
                }
                rows.Add(row);
            }
            sheets.Add((reader.Name, rows));
        } while (reader.NextResult());
        return sheets;
    }

    /// <summary>
    /// Finds the calendar on a sheet: the row of weekday names (Sunday … Saturday) gives the day columns, and every row
    /// below it with dates in those columns starts a week. The rows between one week's dates and the next are the lines
    /// people write in. Returns null for a sheet that isn't a month calendar.
    /// </summary>
    private static Parsed? Parse(List<object?[]> grid)
    {
        int headerRow = -1;
        var dayCols = new List<int>();
        for (int r = 0; r < Math.Min(15, grid.Count) && headerRow < 0; r++)
        {
            var cols = new List<int>();
            for (int c = 0; c < grid[r].Length; c++)
                if (Text(grid[r][c]).ToLowerInvariant() is var t && Weekdays.Any(w => t == w || (t.Length >= 3 && w.StartsWith(t) && t.Length <= 4)))
                    cols.Add(c);
            if (cols.Count >= 5) { headerRow = r; dayCols = cols; }
        }
        if (headerRow < 0) return null;

        var dateRows = new List<int>();
        for (int r = headerRow + 1; r < grid.Count; r++)
            if (dayCols.Any(c => AsDate(Cell(grid, r, c)) is not null)) dateRows.Add(r);
        if (dateRows.Count == 0) return null;

        int height = dateRows.Count > 1 ? dateRows[1] - dateRows[0] : 6;
        var days = new List<VacationDay>();
        var notes = new List<VacationDay>();
        for (int w = 0; w < dateRows.Count; w++)
        {
            int r = dateRows[w];
            int end = w + 1 < dateRows.Count ? dateRows[w + 1] : Math.Min(grid.Count, r + height);
            var slots = Enumerable.Range(r + 1, Math.Max(0, end - r - 1)).ToList();
            foreach (var c in dayCols)
            {
                var date = AsDate(Cell(grid, r, c));
                var lines = slots.Select(s => new VacationLine(s + 1, c, Text(Cell(grid, s, c)))).Where(l => l.Text.Length > 0).ToList();
                if (date is { } d)
                {
                    var holiday = dayCols.Contains(c + 1) ? "" : Text(Cell(grid, r, c + 1));
                    days.Add(new VacationDay { Date = d.Date, Row = r + 1, Column = c, Holiday = holiday, SlotRows = slots.Select(s => s + 1).ToList(), Lines = lines });
                }
                else if (w == dateRows.Count - 1 && days.Count > 0)
                {
                    // The empty boxes after the month ends are the Notes box. "Notes:" itself is a label, not a note.
                    var label = Text(Cell(grid, r, c));
                    notes.Add(new VacationDay { Date = DateTime.MinValue, Row = r + 1, Column = c, Holiday = label, SlotRows = slots.Select(s => s + 1).ToList(), Lines = lines });
                }
            }
        }
        if (days.Count == 0) return null;
        var month = days.GroupBy(d => (d.Date.Year, d.Date.Month)).OrderByDescending(g => g.Count()).First().Key;
        days = days.Where(d => d.Date.Year == month.Year && d.Date.Month == month.Month).OrderBy(d => d.Date).ToList();
        return new Parsed(month.Year, month.Month, days, notes);
    }

    private static object? Cell(List<object?[]> grid, int r, int c) => r < grid.Count && c < grid[r].Length ? grid[r][c] : null;

    private static DateTime? AsDate(object? v) => v switch
    {
        DateTime d => d,
        // A date cell that lost its date format reads as a plain number of days.
        double n when n > 36000 && n < 80000 && Math.Abs(n - Math.Round(n)) < 1e-9 => DateTime.FromOADate(n),
        _ => null,
    };

    private static string Text(object? v) => v switch
    {
        null => "",
        string s => s.Trim(),
        DateTime d => d.ToString("d", CultureInfo.CurrentCulture),
        double n => n.ToString(CultureInfo.CurrentCulture),
        _ => v.ToString()?.Trim() ?? "",
    };

    private static string? ActiveSheet(byte[] bytes)
    {
        try
        {
            using var doc = DocumentFormat.OpenXml.Packaging.SpreadsheetDocument.Open(new MemoryStream(bytes), false);
            var wb = doc.WorkbookPart?.Workbook;
            var tab = wb?.BookViews?.Elements<DocumentFormat.OpenXml.Spreadsheet.WorkbookView>().FirstOrDefault()?.ActiveTab?.Value ?? 0;
            return wb?.Sheets?.Elements<DocumentFormat.OpenXml.Spreadsheet.Sheet>().ElementAtOrDefault((int)tab)?.Name?.Value;
        }
        catch { return null; }
    }

    private static string? LastSavedBy(byte[] bytes, string path)
    {
        if (!ScheduleWriter.CanEdit(path)) return null;
        try
        {
            using var doc = DocumentFormat.OpenXml.Packaging.SpreadsheetDocument.Open(new MemoryStream(bytes), false);
            return doc.PackageProperties.LastModifiedBy;
        }
        catch { return null; }
    }
}

/// <summary>
/// Writes changed lines into the vacation calendar with the same care as the schedule: backup first, never while
/// someone has it open in Excel, and never over a line someone else changed since Foreman read it.
/// </summary>
public static class VacationWriter
{
    public static string BackupFolder { get; } = Path.Combine(SettingsStore.DefaultFolder, "Vacation backups");

    public static string Save(VacationMonth loaded, IReadOnlyList<CellEdit> edits)
    {
        var path = loaded.FilePath;
        if (!ScheduleWriter.CanEdit(path))
            throw new ScheduleSaveException($"Foreman can only edit .xlsx and .xlsm files, and this calendar is {Path.GetExtension(path)}. " +
                                            "If it's saved in Excel as .xlsx once, Foreman can edit it.");
        if (edits.Count == 0) return "";

        // Only the lines under a day, or in the Notes box, can be changed. Never the dates or the holidays.
        var allowed = loaded.Days.Concat(loaded.NoteBoxes).SelectMany(d => d.SlotRows.Select(r => (r, d.Column))).ToHashSet();
        if (edits.Any(e => !allowed.Contains((e.Row, e.Column))))
            throw new ScheduleSaveException("Foreman only writes in the lines under each day. Nothing was saved.");

        return ScheduleWriter.WriteSafely(path, "the vacation calendar", BackupFolder, original =>
        {
            var now = VacationReader.CellTexts(original, loaded.SheetName);
            var clashes = edits.Where(e => (now.GetValueOrDefault((e.Row, e.Column)) ?? "") is var cur && cur != e.Old && cur != e.New)
                .Select(e => $"\"{now.GetValueOrDefault((e.Row, e.Column))}\" (was \"{e.Old}\")").ToList();
            if (clashes.Count > 0)
                throw new ScheduleSaveException($"Someone changed {(clashes.Count == 1 ? "a line" : clashes.Count + " lines")} you edited since Foreman read the calendar, " +
                                                $"so it didn't save over their work: {string.Join("; ", clashes.Take(3))}. Refresh and check.");

            var updated = ScheduleWriter.ApplyCells(original, loaded.SheetName, edits);

            // Read the result back before it goes anywhere near the shop's file.
            var check = VacationReader.CellTexts(updated, loaded.SheetName);
            foreach (var e in edits)
                if ((check.GetValueOrDefault((e.Row, e.Column)) ?? "") != e.New.Trim())
                    throw new ScheduleSaveException("Foreman stopped before saving because the result didn't read back correctly. The calendar wasn't changed.");
            return updated;
        });
    }
}
