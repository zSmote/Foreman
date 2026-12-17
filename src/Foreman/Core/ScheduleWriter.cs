using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using Font = DocumentFormat.OpenXml.Spreadsheet.Font; // Windows Forms also has a Font

namespace Foreman.Core;

/// <summary>One changed cell: Excel row number (1 = first row), column (0 = A), what it said when loaded, and what it should say now.
/// <paramref name="Fill"/> changes the background color: null leaves it, "" clears it, "#RRGGBB" sets it.
/// <paramref name="Bold"/> null leaves the text as it is, true makes it bold, false takes bold off.</summary>
public sealed record CellEdit(int Row, int Column, string Old, string New, string? Fill = null, bool? Bold = null);

public sealed record ScheduleChanges(IReadOnlyList<CellEdit> Edits, IReadOnlyList<string[]> NewRows);

public sealed record ScheduleSaveResult(int CellsChanged, int RowsAdded, string BackupPath);

/// <summary>A save that was stopped on purpose. The message is written for the person using Foreman.</summary>
public sealed class ScheduleSaveException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Writes edits into the shared schedule workbook, as carefully as it can:
///  - only .xlsx and .xlsm files, edited in place, so formatting, other sheets, formulas and colors stay as they are;
///  - the file is locked while Foreman saves, and nothing is saved if someone has it open in Excel;
///  - nothing is saved if someone else changed one of the same cells since it was loaded;
///  - formula cells are never overwritten;
///  - a copy of the file is kept in the backups folder before every save, and the result is read back before it's written.
/// </summary>
public static class ScheduleWriter
{
    public static string BackupFolder { get; } = Path.Combine(SettingsStore.DefaultFolder, "Schedule backups");
    private const int BackupsToKeep = 50;

    public static bool CanEdit(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".xlsx" or ".xlsm";

    public static ScheduleSaveResult Save(AppSettings settings, ScheduleData loaded, ScheduleChanges changes)
    {
        var path = loaded.FilePath;
        if (!CanEdit(path))
            throw new ScheduleSaveException($"Foreman can only edit .xlsx and .xlsm files, and this schedule is {Path.GetExtension(path)}. " +
                                            "If it's saved in Excel as .xlsx once, Foreman can edit it.");
        if (changes.Edits.Count == 0 && changes.NewRows.Count == 0)
            return new ScheduleSaveResult(0, 0, "");

        // Other people come first. Foreman never saves while someone has the workbook open in Excel, does all its
        // work on a copy in memory without locking the file, and only holds the file for the moment it takes to write.
        for (int attempt = 0; ; attempt++)
        {
            ThrowIfOpenInExcel(path);
            var original = ReadShared(path);

            // What does the file say right now? Someone may have saved it since Foreman loaded it.
            var sheetSettings = new AppSettings { ScheduleSheet = loaded.SheetName, HeaderRow = loaded.HeaderRow };
            var current = ScheduleReader.Load(sheetSettings, original, path);
            CheckForConflicts(loaded, current, changes);

            var updated = Apply(original, loaded.SheetName, current, changes);

            // Read the result back before it goes anywhere near the shop's file.
            var check = ScheduleReader.Load(sheetSettings, updated, path);
            var expectedRows = current.Table.Rows.Count + changes.NewRows.Count(r => r.Any(v => !string.IsNullOrWhiteSpace(v)));
            if (check.Table.Columns.Count < current.Table.Columns.Count || check.Table.Rows.Count < current.Table.Rows.Count || check.Table.Rows.Count > expectedRows)
                throw new ScheduleSaveException("Foreman stopped before saving because the result didn't read back correctly. The schedule wasn't changed.");

            var backup = WriteBackup(path, original);

            // The short part: check nobody opened or saved it in the meantime, then write.
            ThrowIfOpenInExcel(path);
            FileStream fs;
            try { fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException ex) when (IsSharingViolation(ex))
            {
                throw new ScheduleSaveException($"{LockOwner(path) ?? "Someone"} has the schedule open right now, so Foreman didn't save. " +
                                                "Your changes are still here. Save again once they've closed it.", ex);
            }
            catch (UnauthorizedAccessException ex)
            {
                throw new ScheduleSaveException("Windows says you don't have permission to change the schedule file.", ex);
            }

            using (fs)
            {
                var now = new byte[fs.Length];
                fs.ReadExactly(now);
                if (!now.AsSpan().SequenceEqual(original))
                {
                    // Someone saved while Foreman was getting ready. Start over from their version.
                    if (attempt < 2) continue;
                    throw new ScheduleSaveException("The schedule keeps changing while Foreman tries to save, so it backed off. Your changes are still here. Try again in a minute.");
                }
                try
                {
                    fs.Position = 0;
                    fs.SetLength(0);
                    fs.Write(updated);
                    fs.Flush(flushToDisk: true);
                }
                catch (Exception ex)
                {
                    try { fs.Position = 0; fs.SetLength(0); fs.Write(original); fs.Flush(true); } catch { /* the backup still has it */ }
                    throw new ScheduleSaveException($"Saving failed partway, so Foreman put the original back. A copy is also in {backup}.", ex);
                }
            }
            return new ScheduleSaveResult(changes.Edits.Count, changes.NewRows.Count, backup);
        }
    }

    private static byte[] ReadShared(string path)
    {
        using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var buffer = new MemoryStream();
        f.CopyTo(buffer);
        return buffer.ToArray();
    }

    /// <summary>Excel keeps a "~$name.xlsx" file next to a workbook while someone has it open. If it's there, Foreman waits its turn.</summary>
    private static void ThrowIfOpenInExcel(string path)
    {
        var owner = Path.Combine(Path.GetDirectoryName(path)!, "~$" + Path.GetFileName(path));
        if (!File.Exists(owner)) return;
        // A "~$" file can be left behind when Excel crashes. Excel holds the workbook itself while it's really open,
        // so if the workbook can be opened on its own for a moment, the "~$" file is stale and nobody is in it.
        try { using var probe = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None); return; }
        catch (IOException ex) when (IsSharingViolation(ex)) { }
        catch (UnauthorizedAccessException) { }
        throw new ScheduleSaveException($"{LockOwner(path) ?? "Someone"} has the schedule open in Excel right now, so Foreman didn't save. " +
                                        "They come first. Your changes are still here. Save again once they've closed it.");
    }

    private static void CheckForConflicts(ScheduleData loaded, ScheduleData current, ScheduleChanges changes)
    {
        var loadedCols = loaded.Table.Columns.Cast<System.Data.DataColumn>().Select(c => c.ColumnName).ToList();
        var currentCols = current.Table.Columns.Cast<System.Data.DataColumn>().Select(c => c.ColumnName).ToList();
        if (!currentCols.Take(loadedCols.Count).SequenceEqual(loadedCols))
            throw new ScheduleSaveException("Someone changed the schedule's columns since you loaded it, so Foreman didn't save. Refresh the schedule and make your changes again.");

        var rowIndex = new Dictionary<int, int>();
        for (int i = 0; i < current.RowNumbers.Count; i++) rowIndex[current.RowNumbers[i]] = i;

        var clashes = new List<string>();
        foreach (var e in changes.Edits)
        {
            var now = rowIndex.TryGetValue(e.Row, out var i) && e.Column < current.Table.Columns.Count
                ? (string)current.Table.Rows[i][e.Column] : "";
            if (now != e.Old && now != e.New)
                clashes.Add($"{ColumnName(e.Column)}{e.Row} ({loadedCols.ElementAtOrDefault(e.Column) ?? "?"}) is now \"{now}\"");
        }
        if (clashes.Count > 0)
            throw new ScheduleSaveException($"Someone changed {(clashes.Count == 1 ? "a cell" : clashes.Count + " cells")} you edited since you loaded the schedule, " +
                                            $"so Foreman didn't save over their work: {string.Join("; ", clashes.Take(3))}{(clashes.Count > 3 ? "…" : "")}. Refresh and check them.");
    }

    private static byte[] Apply(byte[] original, string sheetName, ScheduleData current, ScheduleChanges changes)
    {
        using var ms = new MemoryStream();
        ms.Write(original);
        ms.Position = 0;
        using (var doc = SpreadsheetDocument.Open(ms, true))
        {
            var wb = doc.WorkbookPart ?? throw new ScheduleSaveException("The schedule file looks damaged (no workbook inside).");
            var sheet = wb.Workbook.Sheets?.Elements<Sheet>().FirstOrDefault(s => string.Equals(s.Name?.Value, sheetName, StringComparison.OrdinalIgnoreCase))
                        ?? throw new ScheduleSaveException($"Can't find the sheet \"{sheetName}\" in the schedule any more.");
            var wsPart = (WorksheetPart)wb.GetPartById(sheet.Id!.Value!);
            var data = wsPart.Worksheet.GetFirstChild<SheetData>() ?? wsPart.Worksheet.AppendChild(new SheetData());
            var styles = new StyleInfo(wb);
            var strings = new SharedStrings(wb);

            // Never write over a formula.
            foreach (var e in changes.Edits)
                if (FindCell(data, e.Row, e.Column)?.CellFormula is not null)
                    throw new ScheduleSaveException($"Cell {ColumnName(e.Column)}{e.Row} is worked out by a formula in Excel, so Foreman won't change it.");

            var fills = new FillStyles(wb);
            foreach (var e in changes.Edits)
            {
                var cell = GetOrCreateCell(data, e.Row, e.Column);
                if (e.New != e.Old) SetValue(cell, e.New, styles, strings);
                if (e.Fill is not null) cell.StyleIndex = fills.WithFill(cell.StyleIndex?.Value ?? 0, e.Fill);
                if (e.Bold is { } bold) cell.StyleIndex = fills.WithBold(cell.StyleIndex?.Value ?? 0, bold);
            }

            if (changes.NewRows.Count > 0)
            {
                int template = current.RowNumbers.Count > 0 ? current.RowNumbers[^1] : current.HeaderRow;
                var templateRow = data.Elements<Row>().FirstOrDefault(r => r.RowIndex?.Value == (uint)template);
                int next = template + 1; // the last machine row; the notes under it (if any) are checked below
                foreach (var values in changes.NewRows)
                {
                    if (!values.Any(v => !string.IsNullOrWhiteSpace(v))) continue;
                    // The notes at the bottom of the sheet may start right under the last machine. Never write over them.
                    if (RowHasValues(data, next))
                        throw new InvalidOperationException($"Row {next} under the last machine isn't empty (the notes start there). Insert a blank row in Excel first, then add the job in Foreman. Nothing was saved.");
                    AddRow(data, templateRow, template, next, values, styles, strings);
                    next++;
                }
                if (current.RowNumbers.Count > 0) ExtendTables(wsPart, template, next - 1);
            }

            // Ask Excel to recalculate formulas when the file is next opened.
            var calc = wb.Workbook.CalculationProperties ??= new CalculationProperties();
            calc.FullCalculationOnLoad = true;

            strings.Save();
            wsPart.Worksheet.Save();
            wb.Workbook.Save();
        }
        return ms.ToArray();
    }

    // ---------- Rows and cells ----------

    private static bool RowHasValues(SheetData data, int rowNumber) =>
        data.Elements<Row>().FirstOrDefault(r => r.RowIndex?.Value == (uint)rowNumber)?
            .Elements<Cell>().Any(c => c.CellValue is not null || c.InlineString is not null || c.CellFormula is not null) == true;

    private static Cell? FindCell(SheetData data, int rowNumber, int column)
    {
        var row = data.Elements<Row>().FirstOrDefault(r => r.RowIndex?.Value == (uint)rowNumber);
        var reference = ColumnName(column) + rowNumber;
        return row?.Elements<Cell>().FirstOrDefault(c => string.Equals(c.CellReference?.Value, reference, StringComparison.OrdinalIgnoreCase));
    }

    private static Row GetOrCreateRow(SheetData data, int rowNumber)
    {
        var row = data.Elements<Row>().FirstOrDefault(r => r.RowIndex?.Value == (uint)rowNumber);
        if (row is not null) return row;
        row = new Row { RowIndex = (uint)rowNumber };
        var after = data.Elements<Row>().FirstOrDefault(r => (r.RowIndex?.Value ?? 0) > (uint)rowNumber);
        if (after is null) data.AppendChild(row); else data.InsertBefore(row, after);
        return row;
    }

    private static Cell GetOrCreateCell(SheetData data, int rowNumber, int column)
    {
        var row = GetOrCreateRow(data, rowNumber);
        var reference = ColumnName(column) + rowNumber;
        var cell = row.Elements<Cell>().FirstOrDefault(c => string.Equals(c.CellReference?.Value, reference, StringComparison.OrdinalIgnoreCase));
        if (cell is not null) return cell;
        cell = new Cell { CellReference = reference };
        var after = row.Elements<Cell>().FirstOrDefault(c => ColumnIndex(c.CellReference?.Value) > column);
        if (after is null) row.AppendChild(cell); else row.InsertBefore(cell, after);
        if (row.Spans is not null) row.Spans = null; // Excel works these out again
        return cell;
    }

    private static void AddRow(SheetData data, Row? template, int templateNumber, int rowNumber, string[] values, StyleInfo styles, SharedStrings strings)
    {
        var row = GetOrCreateRow(data, rowNumber);
        if (template is not null)
        {
            if (template.StyleIndex is not null) { row.StyleIndex = template.StyleIndex.Value; row.CustomFormat = template.CustomFormat; }
            if (template.Height is not null) { row.Height = template.Height.Value; row.CustomHeight = template.CustomHeight; }
            // Same look as the row above, and the same formulas pointed at the new row.
            foreach (var t in template.Elements<Cell>())
            {
                int col = ColumnIndex(t.CellReference?.Value);
                if (col < 0) continue;
                var cell = GetOrCreateCell(data, rowNumber, col);
                if (t.StyleIndex is not null) cell.StyleIndex = t.StyleIndex.Value;
                if (t.CellFormula is { Text.Length: > 0 } f && (col >= values.Length || string.IsNullOrWhiteSpace(values[col])) && f.SharedIndex is null)
                    cell.CellFormula = new CellFormula(ShiftRow(f.Text, templateNumber, rowNumber));
            }
        }
        for (int c = 0; c < values.Length; c++)
        {
            if (string.IsNullOrWhiteSpace(values[c])) continue;
            var cell = GetOrCreateCell(data, rowNumber, c);
            cell.CellFormula = null;
            SetValue(cell, values[c], styles, strings, template?.Elements<Cell>().FirstOrDefault(t => ColumnIndex(t.CellReference?.Value) == c));
        }
    }

    /// <summary>Points relative references to <paramref name="from"/> (like D12, not D$12) at <paramref name="to"/>.</summary>
    internal static string ShiftRow(string formula, int from, int to) =>
        Regex.Replace(formula, @"(?<![A-Za-z0-9_$!""'])(\$?[A-Z]{1,3})" + from + @"(?![0-9(])", m => m.Groups[1].Value + to);

    private static void ExtendTables(WorksheetPart wsPart, int oldLastRow, int newLastRow)
    {
        if (newLastRow <= oldLastRow) return;
        foreach (var tp in wsPart.TableDefinitionParts)
        {
            var t = tp.Table;
            var m = Regex.Match(t.Reference?.Value ?? "", @"^([A-Z]+)(\d+):([A-Z]+)(\d+)$");
            if (!m.Success || int.Parse(m.Groups[4].Value) != oldLastRow) continue;
            var newRef = $"{m.Groups[1].Value}{m.Groups[2].Value}:{m.Groups[3].Value}{newLastRow}";
            t.Reference = newRef;
            if (t.AutoFilter is not null) t.AutoFilter.Reference = newRef;
            t.Save();
        }
    }

    private static void SetValue(Cell cell, string text, StyleInfo styles, SharedStrings strings, Cell? styleFrom = null)
    {
        text = text.Trim();
        cell.CellFormula = null;
        cell.InlineString = null;
        if (text.Length == 0) { cell.CellValue = null; cell.DataType = null; return; }

        bool wasText = cell.DataType?.Value is { } dt && (dt == CellValues.SharedString || dt == CellValues.String || dt == CellValues.InlineString);
        uint style = cell.StyleIndex?.Value ?? styleFrom?.StyleIndex?.Value ?? 0;

        if (!wasText && styles.IsDate(style) && DateTime.TryParse(text, CultureInfo.CurrentCulture, DateTimeStyles.AllowWhiteSpaces, out var date))
        {
            cell.DataType = null;
            cell.CellValue = new CellValue(date.ToOADate().ToString(CultureInfo.InvariantCulture));
            return;
        }
        if (!wasText && !styles.IsText(style) && LooksNumeric(text, out var number))
        {
            cell.DataType = null;
            cell.CellValue = new CellValue(number.ToString("R", CultureInfo.InvariantCulture));
            return;
        }
        cell.DataType = CellValues.SharedString;
        cell.CellValue = new CellValue(strings.Index(text).ToString(CultureInfo.InvariantCulture));
    }

    private static bool LooksNumeric(string text, out double number)
    {
        number = 0;
        // Keep things like "007" or "1e5" as typed.
        if (text.Length > 1 && text[0] == '0' && char.IsDigit(text[1])) return false;
        if (text.Contains('e', StringComparison.OrdinalIgnoreCase)) return false;
        return double.TryParse(text, NumberStyles.Number, CultureInfo.CurrentCulture, out number);
    }

    // ---------- Helpers ----------

    public static string ColumnName(int index)
    {
        var s = "";
        for (index++; index > 0; index = (index - 1) / 26) s = (char)('A' + (index - 1) % 26) + s;
        return s;
    }

    private static int ColumnIndex(string? reference)
    {
        if (string.IsNullOrEmpty(reference)) return -1;
        int n = 0;
        foreach (var ch in reference)
        {
            if (ch is >= 'A' and <= 'Z') n = n * 26 + (ch - 'A' + 1);
            else if (ch is >= 'a' and <= 'z') n = n * 26 + (ch - 'a' + 1);
            else break;
        }
        return n - 1;
    }

    private static bool IsSharingViolation(IOException ex) =>
        (ex.HResult & 0xFFFF) is 32 or 33; // ERROR_SHARING_VIOLATION, ERROR_LOCK_VIOLATION

    /// <summary>Excel's "~$name.xlsx" file says who has a workbook open.</summary>
    internal static string? LockOwner(string path)
    {
        try
        {
            var owner = Path.Combine(Path.GetDirectoryName(path)!, "~$" + Path.GetFileName(path));
            if (!File.Exists(owner)) return null;
            byte[] b;
            using (var f = new FileStream(owner, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                b = new byte[Math.Min(f.Length, 165)];
                f.ReadExactly(b);
            }
            if (b.Length < 2 || b[0] == 0 || b[0] + 1 > b.Length) return null;
            var name = Encoding.Latin1.GetString(b, 1, b[0]).Trim();
            return name.Length > 0 ? name : null;
        }
        catch { return null; }
    }

    private static string WriteBackup(string path, byte[] bytes)
    {
        Directory.CreateDirectory(BackupFolder);
        var name = $"{Path.GetFileNameWithoutExtension(path)} {DateTime.Now:yyyy-MM-dd HHmmss}{Path.GetExtension(path)}";
        var backup = Path.Combine(BackupFolder, name);
        File.WriteAllBytes(backup, bytes);
        foreach (var old in new DirectoryInfo(BackupFolder).GetFiles().OrderByDescending(f => f.LastWriteTimeUtc).Skip(BackupsToKeep))
            try { old.Delete(); } catch { }
        return backup;
    }

    private sealed class StyleInfo
    {
        private readonly List<uint> _formats = new();
        private readonly Dictionary<uint, string> _custom = new();

        public StyleInfo(WorkbookPart wb)
        {
            var ss = wb.WorkbookStylesPart?.Stylesheet;
            if (ss is null) return;
            foreach (var f in ss.NumberingFormats?.Elements<NumberingFormat>() ?? [])
                if (f.NumberFormatId is not null) _custom[f.NumberFormatId.Value] = f.FormatCode?.Value ?? "";
            foreach (var xf in ss.CellFormats?.Elements<CellFormat>() ?? [])
                _formats.Add(xf.NumberFormatId?.Value ?? 0);
        }

        private uint Format(uint style) => style < _formats.Count ? _formats[(int)style] : 0;

        public bool IsText(uint style) => Format(style) == 49 || (_custom.TryGetValue(Format(style), out var c) && c == "@");

        public bool IsDate(uint style)
        {
            var id = Format(style);
            if (id is >= 14 and <= 22 or >= 45 and <= 47) return true;
            if (!_custom.TryGetValue(id, out var code)) return false;
            code = Regex.Replace(code, "\"[^\"]*\"|\\[[^\\]]*\\]|\\\\.", "");
            return Regex.IsMatch(code, "[dmyhs]", RegexOptions.IgnoreCase);
        }
    }

    /// <summary>Makes a copy of a cell's style with a different background color, reusing styles it already made.</summary>
    private sealed class FillStyles(WorkbookPart wb)
    {
        private readonly Dictionary<(uint, string), uint> _made = new();

        public uint WithFill(uint style, string fill)
        {
            fill = fill.Trim().TrimStart('#').ToUpperInvariant();
            if (_made.TryGetValue((style, fill), out var done)) return done;
            var part = wb.WorkbookStylesPart ?? wb.AddNewPart<WorkbookStylesPart>();
            var ss = part.Stylesheet ??= new Stylesheet();
            ss.Fills ??= new Fills(new Fill(new PatternFill { PatternType = PatternValues.None }), new Fill(new PatternFill { PatternType = PatternValues.Gray125 }));
            ss.CellFormats ??= new CellFormats(new CellFormat());
            var formats = ss.CellFormats.Elements<CellFormat>().ToList();
            var baseFormat = style < formats.Count ? formats[(int)style] : new CellFormat();

            uint fillId = 0;
            if (fill.Length == 6 && Regex.IsMatch(fill, "^[0-9A-F]{6}$"))
            {
                var argb = "FF" + fill;
                var list = ss.Fills.Elements<Fill>().ToList();
                int found = list.FindIndex(f => f.PatternFill?.PatternType?.Value == PatternValues.Solid && f.PatternFill.ForegroundColor?.Rgb?.Value == argb);
                if (found < 0)
                {
                    ss.Fills.AppendChild(new Fill(new PatternFill(new ForegroundColor { Rgb = argb }, new BackgroundColor { Indexed = 64 }) { PatternType = PatternValues.Solid }));
                    found = list.Count;
                    ss.Fills.Count = (uint)(list.Count + 1);
                }
                fillId = (uint)found;
            }

            var copy = (CellFormat)baseFormat.CloneNode(true);
            copy.FillId = fillId;
            copy.ApplyFill = fillId != 0;
            ss.CellFormats.AppendChild(copy);
            uint index = (uint)formats.Count;
            ss.CellFormats.Count = index + 1;
            part.Stylesheet.Save();
            _made[(style, fill)] = index;
            return index;
        }

        private readonly Dictionary<(uint, bool), uint> _bolded = new();

        /// <summary>Makes a copy of a cell's style with its font bold (or not bold), keeping the font's size and color.</summary>
        public uint WithBold(uint style, bool bold)
        {
            if (_bolded.TryGetValue((style, bold), out var done)) return done;
            var part = wb.WorkbookStylesPart ?? wb.AddNewPart<WorkbookStylesPart>();
            var ss = part.Stylesheet ??= new Stylesheet();
            ss.Fonts ??= new Fonts(new Font());
            ss.CellFormats ??= new CellFormats(new CellFormat());
            var formats = ss.CellFormats.Elements<CellFormat>().ToList();
            var baseFormat = style < formats.Count ? formats[(int)style] : new CellFormat();
            var fonts = ss.Fonts.Elements<Font>().ToList();
            uint baseFontId = baseFormat.FontId?.Value ?? 0;
            var font = baseFontId < fonts.Count ? (Font)fonts[(int)baseFontId].CloneNode(true) : new Font();

            font.RemoveAllChildren<Bold>();
            // Bold goes first: Excel expects the font's parts in a set order.
            if (bold) font.InsertAt(new Bold(), 0);
            ss.Fonts.AppendChild(font);
            ss.Fonts.Count = (uint)(fonts.Count + 1);

            var copy = (CellFormat)baseFormat.CloneNode(true);
            copy.FontId = (uint)fonts.Count;
            copy.ApplyFont = true;
            ss.CellFormats.AppendChild(copy);
            uint index = (uint)formats.Count;
            ss.CellFormats.Count = index + 1;
            part.Stylesheet.Save();
            _bolded[(style, bold)] = index;
            return index;
        }
    }

    private sealed class SharedStrings
    {
        private readonly WorkbookPart _wb;
        private SharedStringTable? _table;
        private Dictionary<string, int>? _index;
        private bool _changed;

        public SharedStrings(WorkbookPart wb) => _wb = wb;

        public int Index(string text)
        {
            if (_table is null)
            {
                var part = _wb.SharedStringTablePart ?? _wb.AddNewPart<SharedStringTablePart>();
                _table = part.SharedStringTable ??= new SharedStringTable();
                _index = new();
                int i = 0;
                foreach (var item in _table.Elements<SharedStringItem>())
                {
                    if (item.Text is not null && item.Elements<Run>().FirstOrDefault() is null) _index.TryAdd(item.Text.Text, i);
                    i++;
                }
            }
            if (_index!.TryGetValue(text, out var found)) return found;
            var space = text != text.Trim() ? new EnumValue<SpaceProcessingModeValues>(SpaceProcessingModeValues.Preserve) : null;
            _table.AppendChild(new SharedStringItem(new Text(text) { Space = space }));
            var n = _table.Elements<SharedStringItem>().Count() - 1;
            _index[text] = n;
            _changed = true;
            return n;
        }

        public void Save()
        {
            if (!_changed || _table is null) return;
            _table.Count = (uint)_table.Elements<SharedStringItem>().Count();
            _table.UniqueCount = _table.Count;
            _table.Save();
        }
    }
}
