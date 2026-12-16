using System.Globalization;
using System.Text.RegularExpressions;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using Font = DocumentFormat.OpenXml.Spreadsheet.Font;

namespace Foreman.Core;

/// <summary>How a cell looks in Excel: background color, text color and bold. Colors are "#RRGGBB".</summary>
public sealed record CellLook(string? Fill, string? Color, bool Bold);

/// <summary>One entry of the schedule's color key, e.g. "HOT JOB! (1ST PRIORITY)" in red.</summary>
public sealed record ColorKey(string Text, string Fill, int Column = 0, string? Color = null, bool Title = false);

/// <summary>A line under the schedule, like "PLEASE 5S" on a red bar or "UPDATED 12/16/26 09:24 AM".</summary>
public sealed record FooterLine(string Text, string? Fill, string? Color, bool Bold);

/// <summary>Reads cell colors from an .xlsx or .xlsm workbook, so Foreman can show the schedule the way it looks in Excel.</summary>
public sealed class CellLooks
{
    private readonly Dictionary<(int Row, int Col), CellLook> _cells = new();

    public CellLook? Get(int row, int col) => _cells.TryGetValue((row, col), out var l) ? l : null;

    public static CellLooks? Read(byte[] bytes, string path, string sheetName)
    {
        if (!ScheduleWriter.CanEdit(path)) return null;
        try
        {
            using var doc = SpreadsheetDocument.Open(new MemoryStream(bytes), false);
            var wb = doc.WorkbookPart;
            var sheet = wb?.Workbook.Sheets?.Elements<Sheet>().FirstOrDefault(s => string.Equals(s.Name?.Value, sheetName, StringComparison.OrdinalIgnoreCase));
            if (wb is null || sheet?.Id?.Value is null) return null;
            var ws = (WorksheetPart)wb.GetPartById(sheet.Id.Value);
            var palette = new Palette(wb);
            var styles = palette.StyleLooks();

            var result = new CellLooks();
            foreach (var row in ws.Worksheet.Descendants<Row>())
            {
                int r = (int)(row.RowIndex?.Value ?? 0);
                uint? rowStyle = row.CustomFormat?.Value == true ? row.StyleIndex?.Value : null;
                foreach (var cell in row.Elements<Cell>())
                {
                    var style = cell.StyleIndex?.Value ?? rowStyle ?? 0;
                    if (style == 0 || style >= styles.Count || styles[(int)style] is not { } look) continue;
                    int c = ColumnIndex(cell.CellReference?.Value);
                    if (c >= 0) result._cells[(r, c)] = look;
                }
            }
            return result;
        }
        catch (Exception ex)
        {
            Log.Warn($"Schedule: couldn't read cell colors ({ex.Message}). Showing it without colors.");
            return null;
        }
    }

    internal static int ColumnIndex(string? reference)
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

    /// <summary>Turns Excel's color references (RGB, theme + tint, or old palette numbers) into "#RRGGBB".</summary>
    internal sealed class Palette
    {
        private readonly WorkbookPart _wb;
        private readonly List<string> _theme = new();

        private static readonly string[] Indexed =
        {
            "000000","FFFFFF","FF0000","00FF00","0000FF","FFFF00","FF00FF","00FFFF","000000","FFFFFF","FF0000","00FF00","0000FF","FFFF00","FF00FF","00FFFF",
            "800000","008000","000080","808000","800080","008080","C0C0C0","808080","9999FF","993366","FFFFCC","CCFFFF","660066","FF8080","0066CC","CCCCFF",
            "000080","FF00FF","FFFF00","00FFFF","800080","800000","008080","0000FF","00CCFF","CCFFFF","CCFFCC","FFFF99","99CCFF","FF99CC","CC99FF","FFCC99",
            "3366FF","33CCCC","99CC00","FFCC00","FF9900","FF6600","666699","969696","003366","339966","003300","333300","993300","993366","333399","333333",
        };

        public Palette(WorkbookPart wb)
        {
            _wb = wb;
            var scheme = wb.ThemePart?.Theme?.ThemeElements?.ColorScheme;
            if (scheme is not null)
                foreach (var el in scheme.ChildElements)
                {
                    var m = Regex.Match(el.OuterXml, @"(?:srgbClr val|lastClr)=""([0-9A-Fa-f]{6})""");
                    _theme.Add(m.Success ? m.Groups[1].Value.ToUpperInvariant() : "000000");
                }
            // Excel numbers theme colors light-dark, but the file lists them dark-light.
            if (_theme.Count >= 4) { (_theme[0], _theme[1]) = (_theme[1], _theme[0]); (_theme[2], _theme[3]) = (_theme[3], _theme[2]); }
        }

        public List<CellLook?> StyleLooks()
        {
            var ss = _wb.WorkbookStylesPart?.Stylesheet;
            var list = new List<CellLook?>();
            if (ss?.CellFormats is null) return list;
            var fills = ss.Fills?.Elements<Fill>().ToList() ?? new();
            var fonts = ss.Fonts?.Elements<Font>().ToList() ?? new();
            foreach (var xf in ss.CellFormats.Elements<CellFormat>())
            {
                string? fill = null, color = null;
                bool bold = false;
                if (xf.FillId?.Value is uint fi && fi < fills.Count && fills[(int)fi].PatternFill is { } pf
                    && pf.PatternType?.Value is { } pt && pt != PatternValues.None && pt != PatternValues.Gray125)
                    fill = Resolve(pf.ForegroundColor?.Rgb?.Value, pf.ForegroundColor?.Theme?.Value, pf.ForegroundColor?.Tint?.Value, pf.ForegroundColor?.Indexed?.Value);
                if (xf.FontId?.Value is uint fo && fo < fonts.Count)
                {
                    var f = fonts[(int)fo];
                    bold = f.Bold is not null && (f.Bold.Val is null || f.Bold.Val.Value);
                    var c = f.Color;
                    if (c is not null) color = Resolve(c.Rgb?.Value, c.Theme?.Value, c.Tint?.Value, c.Indexed?.Value);
                    if (color is "#000000") color = null;
                }
                if (fill is "#FFFFFF") fill = null;
                list.Add(fill is null && color is null && !bold ? null : new CellLook(fill, color, bold));
            }
            return list;
        }

        private string? Resolve(string? rgb, uint? theme, double? tint, uint? indexed)
        {
            string? hex = null;
            if (!string.IsNullOrEmpty(rgb) && rgb.Length >= 6) hex = rgb[^6..].ToUpperInvariant();
            else if (theme is { } t && t < _theme.Count) hex = _theme[(int)t];
            else if (indexed is { } i && i < Indexed.Length) hex = Indexed[i];
            if (hex is null) return null;
            if (tint is { } tn && tn != 0) hex = ApplyTint(hex, tn);
            return "#" + hex;
        }

        private static string ApplyTint(string hex, double tint)
        {
            int r = int.Parse(hex[..2], NumberStyles.HexNumber), g = int.Parse(hex[2..4], NumberStyles.HexNumber), b = int.Parse(hex[4..], NumberStyles.HexNumber);
            int Adjust(int v) => (int)Math.Round(tint < 0 ? v * (1 + tint) : v + (255 - v) * tint);
            return $"{Adjust(r):X2}{Adjust(g):X2}{Adjust(b):X2}";
        }
    }
}
