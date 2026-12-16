using System.Data;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using ExcelDataReader;

namespace Foreman.Core;

public sealed class ScheduleData
{
    public required DataTable Table { get; init; }

    /// <summary>Cell colors and bold text from the workbook (.xlsx and .xlsm only), by Excel row number and column.</summary>
    public CellLooks? Looks { get; init; }

    /// <summary>What the colors mean, read from colored cells above the heading row.</summary>
    public IReadOnlyList<ColorKey> Key { get; init; } = Array.Empty<ColorKey>();

    /// <summary>The notes under the schedule (rows after the last machine), shown as bars like in Excel.</summary>
    public IReadOnlyList<FooterLine> Footer { get; init; } = Array.Empty<FooterLine>();

    /// <summary>The Excel row number (1 = first row) of each row in <see cref="Table"/>. Column i of the table is Excel column i (0 = A).</summary>
    public required IReadOnlyList<int> RowNumbers { get; init; }

    /// <summary>The Excel row number of the heading row.</summary>
    public int HeaderRow { get; init; } = 1;
    public required IReadOnlyList<string> SheetNames { get; init; }
    public required string SheetName { get; init; }
    public required string FilePath { get; init; }
    public required DateTime FileLastWrite { get; init; }
    public DateTime LoadedAt { get; init; } = DateTime.Now;
    public string? JobColumn { get; init; }
    public string? PartColumn { get; init; }

    /// <summary>Who saved the workbook last, from its document properties (blank if Excel didn't record it).</summary>
    public string? LastModifiedBy { get; init; }
}

/// <summary>
/// Reads the shared schedule workbook. The file is opened for reading, with sharing that lets Excel
/// and everyone else keep it open and keep saving. Edits are written only by <see cref="ScheduleWriter"/>.
/// </summary>
public static class ScheduleReader
{
    public static readonly string[] ExcelExtensions = { ".xlsx", ".xlsm", ".xlsb", ".xls" };

    static ScheduleReader()
    {
        // Needed for old .xls files.
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public static IEnumerable<string> ListExcelFiles(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return Array.Empty<string>();
        return Directory.EnumerateFiles(folder)
            .Where(f => ExcelExtensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase))
            .Select(Path.GetFileName)
            .Where(n => n is not null && !n.StartsWith("~$")) // skip Excel lock files
            .Select(n => n!)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase);
    }

    public static ScheduleData Load(AppSettings settings)
    {
        var path = settings.ScheduleFilePath;
        if (string.IsNullOrEmpty(path))
            throw new InvalidOperationException("No schedule file is set. Pick one on the Configuration tab.");
        if (!File.Exists(path))
            throw new FileNotFoundException($"Can't find the schedule file:\n{path}\n\nCheck the folder on the Configuration tab and that the network drive is connected.");

        // Copy the bytes into memory first so the file is held open for as short a time as possible.
        var buffer = new MemoryStream();
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            fs.CopyTo(buffer);
        return Load(settings, buffer.ToArray(), path);
    }

    /// <summary>Reads a schedule from bytes already in memory (used to check for changes before saving).</summary>
    public static ScheduleData Load(AppSettings settings, byte[] bytes, string path)
    {
        var wanted = settings.ScheduleSheet?.Trim() ?? "";
        var sheetNames = new List<string>();
        DataTable? first = null, match = null;

        using (var reader = ExcelReaderFactory.CreateReader(new MemoryStream(bytes)))
        {
            do
            {
                sheetNames.Add(reader.Name);
                bool isMatch = match is null && wanted.Length > 0 && string.Equals(reader.Name, wanted, StringComparison.OrdinalIgnoreCase);
                if (first is null || isMatch)
                {
                    var grid = ReadSheet(reader);
                    if (first is null) first = grid;
                    if (isMatch) match = grid;
                }
            } while (reader.NextResult());
        }
        if (first is null) throw new InvalidOperationException("The schedule file has no worksheets.");
        var sheet = match ?? first;

        // Row 1 is the default. Many shop sheets put a title and a color key above the real headings, so when the
        // setting is left at 1, Foreman looks for the row that reads most like headings.
        int headerRow = settings.HeaderRow > 1 ? settings.HeaderRow : DetectHeaderRow(sheet);
        var table = Shape(sheet, headerRow, out var rowNumbers);
        var looks = CellLooks.Read(bytes, path, sheet.TableName);
        var footer = SplitFooter(table, rowNumbers, looks);

        return new ScheduleData
        {
            Table = table,
            RowNumbers = rowNumbers,
            HeaderRow = headerRow,
            Looks = looks,
            Key = looks is null ? Array.Empty<ColorKey>() : BuildKey(sheet, headerRow, looks),
            Footer = footer,
            LastModifiedBy = LastSavedBy(bytes, path),
            SheetNames = sheetNames,
            SheetName = sheet.TableName,
            FilePath = path,
            FileLastWrite = File.GetLastWriteTime(path),
            JobColumn = PickColumn(table, settings.JobColumn, "job", "job", "job #", "job#", "job no", "job number", "running"),
            PartColumn = PickColumn(table, settings.PartColumn, "part", "part", "part #", "part#", "part no", "part number"),
        };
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

    /// <summary>Reads one worksheet as the text Excel shows, using each cell's number format, e.g. -14 shown as (14).</summary>
    private static DataTable ReadSheet(IExcelDataReader reader)
    {
        var grid = new DataTable(reader.Name);
        var rows = new List<string[]>();
        int width = 0;
        while (reader.Read())
        {
            var row = new string[reader.FieldCount];
            for (int c = 0; c < row.Length; c++)
            {
                object? value = reader.GetValue(c);
                string? format = null;
                try { format = reader.GetNumberFormatString(c); } catch { }
                row[c] = FormatCell(value, format);
            }
            width = Math.Max(width, row.Length);
            rows.Add(row);
        }
        for (int c = 0; c < width; c++) grid.Columns.Add("c" + c, typeof(string));
        foreach (var r in rows)
        {
            var values = new object[width];
            for (int c = 0; c < width; c++) values[c] = c < r.Length ? r[c] : "";
            grid.Rows.Add(values);
        }
        return grid;
    }

    internal static string FormatCell(object? value, string? format)
    {
        if (value is null or DBNull) return "";
        if (value is string text) return text.Trim();
        if (!string.IsNullOrEmpty(format) && !format.Equals("General", StringComparison.OrdinalIgnoreCase) && value is double or DateTime or int)
        {
            try
            {
                var nf = new ExcelNumberFormat.NumberFormat(format);
                if (nf.IsValid)
                {
                    var shown = nf.Format(value, CultureInfo.CurrentCulture)?.Trim();
                    if (!string.IsNullOrEmpty(shown)) return shown;
                }
            }
            catch { /* fall back to plain text below */ }
        }
        return CellText(value);
    }

    /// <summary>The headings row: among the first 10 rows, the one with the most text labels (not numbers), with data under it.</summary>
    internal static int DetectHeaderRow(DataTable sheet)
    {
        int best = 1, bestCount = -1;
        for (int r = 0; r < Math.Min(10, sheet.Rows.Count - 1); r++)
        {
            int labels = 0;
            for (int c = 0; c < sheet.Columns.Count; c++)
            {
                var t = CellText(sheet.Rows[r][c]);
                if (t.Length > 0 && !double.TryParse(t, NumberStyles.Any, CultureInfo.InvariantCulture, out _)) labels++;
            }
            if (labels > bestCount + 1) { best = r + 1; bestCount = labels; } // needs clearly more labels to move down
        }
        return best;
    }

    /// <summary>
    /// Colored cells with text above the heading row: the title ("NEW JOBS SCHEDULE - FOR REFERENCE ONLY") and what the
    /// colors mean ("HOT JOB! (1ST PRIORITY)"), with the column each one sits over, so they can be drawn like in Excel.
    /// </summary>
    private static IReadOnlyList<ColorKey> BuildKey(DataTable sheet, int headerRow, CellLooks looks)
    {
        var key = new List<ColorKey>();
        for (int r = 0; r < Math.Min(headerRow - 1, sheet.Rows.Count); r++)
            for (int c = 0; c < sheet.Columns.Count; c++)
            {
                var text = CellText(sheet.Rows[r][c]);
                var look = looks.Get(r + 1, c);
                if (text.Length > 0 && look?.Fill is { } fill && !key.Any(k => k.Text == text))
                    key.Add(new ColorKey(text, fill, c, look.Color,
                        Title: Regex.IsMatch(text, @"\b(schedule|reference)\b", RegexOptions.IgnoreCase)));
            }
        return key;
    }

    /// <summary>
    /// Rows at the bottom that don't belong to a machine (no machine number in the first column, and nothing below them
    /// has one either) are the sheet's notes. They come off the table and are returned as footer lines.
    /// </summary>
    private static IReadOnlyList<FooterLine> SplitFooter(DataTable table, List<int> rowNumbers, CellLooks? looks)
    {
        if (table.Columns.Count == 0) return Array.Empty<FooterLine>();
        int first = table.Rows.Count;
        while (first > 0 && !LooksLikeMachine(table.Rows[first - 1][0] as string)) first--;
        if (first == table.Rows.Count || first == 0) return Array.Empty<FooterLine>();
        var lines = new List<FooterLine>();
        for (int i = first; i < table.Rows.Count; i++)
        {
            var row = table.Rows[i];
            var parts = Enumerable.Range(0, table.Columns.Count).Select(c => (row[c] as string ?? "").Trim()).Where(t => t.Length > 0).ToList();
            if (parts.Count == 0 || (parts.Count == 1 && parts[0].Length <= 2 && parts[0].All(char.IsDigit))) continue; // stray counts
            CellLook? look = null;
            if (looks is not null)
                for (int c = 0; c < table.Columns.Count && look?.Fill is null; c++)
                    if (looks.Get(rowNumbers[i], c) is { Fill: not null } l) look = l;
            lines.Add(new FooterLine(string.Join("   ", parts.Where(p => !(p.Length <= 2 && p.All(char.IsDigit)))), look?.Fill, look?.Color, look?.Bold ?? false));
        }
        for (int i = table.Rows.Count - 1; i >= first; i--) { table.Rows.RemoveAt(i); rowNumbers.RemoveAt(i); }
        return lines;
    }

    /// <summary>A machine number in the first column: 13, (14), -32, 21a.</summary>
    private static bool LooksLikeMachine(string? text) =>
        Regex.IsMatch((text ?? "").Trim(), @"^[(\-]?\s*\d{1,4}\s*[a-zA-Z]?\s*\)?$");

    /// <summary>Turns a raw sheet into a table of text, using the given row as headings.</summary>
    internal static DataTable Shape(DataTable sheet, int headerRow) => Shape(sheet, headerRow, out _);

    internal static DataTable Shape(DataTable sheet, int headerRow, out List<int> rowNumbers)
    {
        rowNumbers = new List<int>();
        var result = new DataTable(sheet.TableName);
        int headerIndex = headerRow - 1;
        int colCount = sheet.Columns.Count;

        // Drop trailing columns that are empty everywhere from the heading row down.
        while (colCount > 0 && Enumerable.Range(Math.Min(headerIndex, sheet.Rows.Count), Math.Max(0, sheet.Rows.Count - headerIndex))
                   .All(r => string.IsNullOrWhiteSpace(CellText(sheet.Rows[r][colCount - 1]))))
            colCount--;

        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int c = 0; c < colCount; c++)
        {
            var name = headerIndex < sheet.Rows.Count ? CellText(sheet.Rows[headerIndex][c]).Replace('\n', ' ').Trim() : "";
            if (name.Length == 0) name = $"Column {ColumnLetter(c)}";
            var unique = name;
            for (int n = 2; !used.Add(unique); n++) unique = $"{name} ({n})";
            result.Columns.Add(unique, typeof(string));
        }

        for (int r = headerIndex + 1; r < sheet.Rows.Count; r++)
        {
            var values = new object[colCount];
            bool any = false;
            for (int c = 0; c < colCount; c++)
            {
                var text = CellText(sheet.Rows[r][c]);
                values[c] = text;
                any |= text.Length > 0;
            }
            if (any) { result.Rows.Add(values); rowNumbers.Add(r + 1); }
        }
        return result;
    }

    internal static string CellText(object? value) => value switch
    {
        null or DBNull => "",
        DateTime d when d.TimeOfDay == TimeSpan.Zero => d.ToString("d", CultureInfo.CurrentCulture),
        DateTime d => d.ToString("g", CultureInfo.CurrentCulture),
        double v => v.ToString("0.####", CultureInfo.CurrentCulture),
        bool b => b ? "Yes" : "No",
        _ => value.ToString()?.Trim() ?? "",
    };

    private static string? PickColumn(DataTable table, string configured, string keyword, params string[] preferred)
    {
        var names = table.Columns.Cast<DataColumn>().Select(c => c.ColumnName).ToList();
        if (!string.IsNullOrWhiteSpace(configured))
        {
            var match = names.FirstOrDefault(n => string.Equals(n, configured.Trim(), StringComparison.OrdinalIgnoreCase));
            if (match is not null) return match;
        }
        foreach (var p in preferred)
        {
            var exact = names.FirstOrDefault(n => string.Equals(n.Trim(), p, StringComparison.OrdinalIgnoreCase));
            if (exact is not null) return exact;
        }
        return names.Where(n => n.Contains(keyword, StringComparison.OrdinalIgnoreCase)).OrderBy(n => n.Length).FirstOrDefault();
    }

    private static string ColumnLetter(int index)
    {
        var s = "";
        for (index++; index > 0; index = (index - 1) / 26) s = (char)('A' + (index - 1) % 26) + s;
        return s;
    }

    /// <summary>Rows where any column (or just <paramref name="column"/>) contains the text.</summary>
    public static DataTable Filter(DataTable source, string text, string? column = null)
    {
        if (string.IsNullOrWhiteSpace(text)) return source;
        text = text.Trim();
        var result = source.Clone();
        var cols = column is null
            ? source.Columns.Cast<DataColumn>().ToArray()
            : new[] { source.Columns[column]! };
        foreach (DataRow row in source.Rows)
            if (cols.Any(c => ((string)row[c]).Contains(text, StringComparison.OrdinalIgnoreCase)))
                result.ImportRow(row);
        return result;
    }
}
