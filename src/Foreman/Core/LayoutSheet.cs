using System.Text.RegularExpressions;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using A = DocumentFormat.OpenXml.Drawing;
using DW = DocumentFormat.OpenXml.Drawing.Wordprocessing;
using PIC = DocumentFormat.OpenXml.Drawing.Pictures;

namespace Foreman.Core;

/// <summary>
/// The shop's "Tool Set Up Sheet For Davenport" (Form QF 7.5-1), filled in from Foreman.
/// Foreman starts from the shop's own blank Word file and only writes text into its table cells (and a sketch picture),
/// so the printout looks exactly like the paper form. The same cells are read back to edit a saved layout.
/// </summary>
public static class LayoutSheet
{
    /// <summary>Fields next to a printed label, by key: the label as it reads on the form.</summary>
    private static readonly (string Key, string Label)[] Labeled =
    {
        ("secPerPiece", "Seconds per Piece:"), ("perHour", "Net Production per Hour:"),
        ("spindle", "Spindle :"), ("gears", "Gears:"), ("feedGears", "Feed Gears:"), ("threadGears", "Threading Gears:"),
        ("approvedBy", "Approved By:"), ("attach1", "Attachments:"), ("material", "Material"), ("date", "Date:"),
        ("rev", "Rev:"), ("job", "Job"),
    };
    public const string OpLetters = "ABCDE";
    public const int OpColumns = 7; // Operations, Tools Used, Cams Used, Feed of Tool, Feed Per Rev., Effective Rev's, Location of Block

    public sealed class Data
    {
        public Dictionary<string, string> Fields { get; set; } = new();
        /// <summary>The sketch picture as a data URL (data:image/png;base64,...), or empty.</summary>
        public string Sketch { get; set; } = "";
        /// <summary>The approvals box from the page footer, row by row (shown and printed, never edited).</summary>
        public List<List<string>> Approvals { get; set; } = new();
    }

    /// <summary>The approvals table in the document's page footer, as rows of cell text. Empty when there isn't one.</summary>
    public static List<List<string>> ReadApprovals(byte[] docx)
    {
        try
        {
            using var doc = WordprocessingDocument.Open(new MemoryStream(docx), false);
            foreach (var part in doc.MainDocumentPart?.FooterParts ?? Enumerable.Empty<FooterPart>())
            {
                var table = part.Footer?.Descendants<Table>().FirstOrDefault(t => t.InnerText.Contains("Approvals", StringComparison.OrdinalIgnoreCase));
                if (table is null) continue;
                return table.Elements<TableRow>().Select(r => r.Elements<TableCell>().Select(c => Norm(CellText(c))).ToList()).ToList();
            }
        }
        catch { }
        return new();
    }

    /// <summary>True when the bytes are a .docx that looks like the set-up sheet.</summary>
    public static bool IsLayout(byte[] docx)
    {
        try
        {
            using var doc = WordprocessingDocument.Open(new MemoryStream(docx), false);
            var table = doc.MainDocumentPart?.Document.Body?.Elements<Table>().FirstOrDefault();
            if (table is null) return false;
            var text = Norm(table.InnerText);
            return text.Contains("Seconds per Piece", StringComparison.OrdinalIgnoreCase) && text.Contains("Tools Used", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    public static Data Read(byte[] docx)
    {
        var data = new Data();
        using var doc = WordprocessingDocument.Open(new MemoryStream(docx), false);
        var main = doc.MainDocumentPart!;
        var map = Map(main);
        foreach (var (key, cell, label) in map.Labeled)
            data.Fields[key] = ValueAfterLabel(cell, label);
        foreach (var (key, cell) in map.Plain)
            data.Fields[key] = CellText(cell);
        if (map.Sketch is { } sk && sk.Descendants<A.Blip>().FirstOrDefault()?.Embed?.Value is { } rid
            && main.GetPartById(rid) is ImagePart img)
        {
            using var s = img.GetStream();
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            data.Sketch = $"data:{img.ContentType};base64,{Convert.ToBase64String(ms.ToArray())}";
        }
        data.Approvals = ReadApprovals(docx);
        return data;
    }

    /// <summary>Fills a copy of the blank form and returns the new .docx.</summary>
    public static byte[] Fill(byte[] template, Data data)
    {
        using var ms = new MemoryStream();
        ms.Write(template);
        ms.Position = 0;
        using (var doc = WordprocessingDocument.Open(ms, true))
        {
            var main = doc.MainDocumentPart ?? throw new InvalidDataException("The blank layout has no document inside.");
            var map = Map(main);
            string V(string key) => data.Fields.TryGetValue(key, out var v) ? v ?? "" : "";
            foreach (var (key, cell, label) in map.Labeled) SetAfterLabel(cell, label, V(key));
            foreach (var (key, cell) in map.Plain) SetCell(cell, V(key));
            if (map.Sketch is { } sketch) SetSketch(main, sketch, data.Sketch);
            doc.PackageProperties.Title = "Tool Set Up Sheet" + (V("job").Length > 0 ? " - Job " + V("job") : "");
            doc.PackageProperties.Modified = DateTime.UtcNow;
            main.Document.Save();
        }
        return ms.ToArray();
    }

    // ---------- Finding the cells ----------

    private sealed class CellMap
    {
        public List<(string Key, TableCell Cell, string Label)> Labeled { get; } = new();
        public List<(string Key, TableCell Cell)> Plain { get; } = new();
        public TableCell? Sketch { get; set; }
    }

    private static CellMap Map(MainDocumentPart main)
    {
        var table = main.Document.Body?.Elements<Table>().FirstOrDefault()
                    ?? throw new InvalidDataException("This doesn't look like the blank layout: it has no table.");
        var rows = table.Elements<TableRow>().ToList();
        var map = new CellMap();

        foreach (var (key, label) in Labeled)
        {
            var cell = rows.SelectMany(r => r.Elements<TableCell>()).FirstOrDefault(c => StartsWithLabel(c, label));
            if (cell is not null) map.Labeled.Add((key, cell, label));
        }

        // "Layout of Operations, Tools and Feeds for" ... the blank cell under it, on the row with Rev: and Job.
        var revRow = rows.FirstOrDefault(r => r.Elements<TableCell>().Any(c => StartsWithLabel(c, "Rev:")));
        if (revRow?.Elements<TableCell>().FirstOrDefault() is { } partCell && !StartsWithLabel(partCell, "Rev:"))
            map.Plain.Add(("part", partCell));

        // Two spare lines under Attachments.
        var attachRow = rows.FindIndex(r => r.Elements<TableCell>().Any(c => StartsWithLabel(c, "Attachments:")));
        if (attachRow >= 0)
            for (int i = attachRow + 1, n = 2; i < rows.Count && n <= 3; i++)
            {
                var cells = rows[i].Elements<TableCell>().ToList();
                if (cells.Count == 0 || cells.Any(c => StartsWithLabel(c, "Material") || StartsWithLabel(c, "Date:"))) break;
                map.Plain.Add(($"attach{n++}", cells[^1]));
            }

        // Operations A to E: the row with the letter and the row under it, seven columns after the letter.
        foreach (var letter in OpLetters)
        {
            var at = rows.FindIndex(r => r.Elements<TableCell>().FirstOrDefault() is { } c && Norm(CellText(c)) == letter.ToString());
            if (at < 0) continue;
            for (int line = 0; line < 2 && at + line < rows.Count; line++)
            {
                var cells = rows[at + line].Elements<TableCell>().ToList();
                for (int col = 0; col < OpColumns && col + 1 < cells.Count; col++)
                    map.Plain.Add(($"op.{letter}{line + 1}.{col}", cells[col + 1]));
            }
        }

        // NOTES: the box beside the label, then the plain lines at the end of the table.
        var notesRow = rows.FindIndex(r => r.Elements<TableCell>().Any(c => StartsWithLabel(c, "NOTES:")));
        if (notesRow >= 0)
        {
            var cells = rows[notesRow].Elements<TableCell>().ToList();
            var label = cells.FindIndex(c => StartsWithLabel(c, "NOTES:"));
            if (label + 1 < cells.Count) map.Plain.Add(("notes", cells[label + 1]));
            int n = 2;
            for (int i = notesRow + 1; i < rows.Count && n <= 9; i++)
            {
                var only = rows[i].Elements<TableCell>().ToList();
                if (only.Count == 1) map.Plain.Add(($"notes{n++}", only[0]));
            }
        }

        map.Sketch = rows.SelectMany(r => r.Elements<TableCell>()).FirstOrDefault(c => StartsWithLabel(c, "Sketch of Piece"));
        return map;
    }

    // ---------- Text in cells ----------

    private static string Norm(string s) => Regex.Replace(s ?? "", @"\s+", " ").Trim();

    private static bool StartsWithLabel(TableCell c, string label)
    {
        // A cell merged down from the row above repeats nothing, so only the cell that starts the merge matches.
        if (c.TableCellProperties?.VerticalMerge is { } vm && (vm.Val is null || vm.Val.Value == MergedCellValues.Continue)) return false;
        return Norm(CellText(c)).StartsWith(Norm(label), StringComparison.OrdinalIgnoreCase);
    }

    private static string ParaText(Paragraph p) =>
        string.Concat(p.Descendants().Select(e => e switch { Text t => t.Text, TabChar => "\t", Break => "\n", _ => "" }));

    private static string CellText(TableCell c) =>
        string.Join("\n", c.Elements<Paragraph>().Select(ParaText)).Trim();

    private static string ValueAfterLabel(TableCell cell, string label)
    {
        var paras = cell.Elements<Paragraph>().ToList();
        var at = paras.FindIndex(p => Norm(ParaText(p)).StartsWith(Norm(label), StringComparison.OrdinalIgnoreCase));
        if (at < 0) return "";
        var first = ParaText(paras[at]);
        // Drop the label itself, allowing for the form's own spacing inside it.
        var rest = Regex.Replace(first, "^\\s*" + string.Join("\\s*", Norm(label).Split(' ').Select(Regex.Escape)), "", RegexOptions.IgnoreCase).Trim();
        var more = paras.Skip(at + 1).Select(ParaText).ToList();
        return string.Join("\n", new[] { rest }.Concat(more)).Trim();
    }

    /// <summary>Everything Foreman writes uses one plain look, so the form reads evenly whatever the blank had in each cell.</summary>
    private static RunProperties ValueLook(int halfPoints) => new(
        new RunFonts { Ascii = "Arial", HighAnsi = "Arial", ComplexScript = "Arial" },
        new FontSize { Val = halfPoints.ToString() }, new FontSizeComplexScript { Val = halfPoints.ToString() });

    private static IEnumerable<OpenXmlElement> TextRuns(string value, RunProperties? look)
    {
        var lines = value.Replace("\r\n", "\n").Split('\n');
        var run = new Run();
        if (look is not null) run.Append(look.CloneNode(true));
        for (int i = 0; i < lines.Length; i++)
        {
            if (i > 0) run.Append(new Break());
            run.Append(new Text(lines[i]) { Space = SpaceProcessingModeValues.Preserve });
        }
        yield return run;
    }

    private static void SetAfterLabel(TableCell cell, string label, string value)
    {
        var paras = cell.Elements<Paragraph>().ToList();
        var at = paras.FindIndex(p => Norm(ParaText(p)).StartsWith(Norm(label), StringComparison.OrdinalIgnoreCase));
        if (at < 0) return;
        var labelPara = paras[at];
        // Clear what Foreman wrote last time: runs after the label in its paragraph, and the paragraphs under it.
        var labelRuns = labelPara.Elements<Run>().ToList();
        var labelNorm = Norm(label);
        int keep = 0; var seen = "";
        for (; keep < labelRuns.Count && Norm(seen).Length < labelNorm.Length; keep++)
            seen += string.Concat(labelRuns[keep].Descendants<Text>().Select(t => t.Text));
        foreach (var r in labelRuns.Skip(keep)) r.Remove();
        var look = ValueLook(20);
        var below = paras.Skip(at + 1).ToList();
        foreach (var p in below.Skip(1)) p.Remove();
        if (value.Length == 0)
        {
            if (below.Count > 0) foreach (var r in below[0].Elements<Run>().ToList()) r.Remove();
            return;
        }
        if (below.Count > 0)
        {
            // The form leaves an empty line under some labels for the answer; use it.
            foreach (var r in below[0].Elements<Run>().ToList()) r.Remove();
            foreach (var r in TextRuns(value, look)) below[0].Append(r);
        }
        else
        {
            foreach (var r in TextRuns(" " + value, look)) labelPara.Append(r);
        }
    }

    private static void SetCell(TableCell cell, string value)
    {
        var paras = cell.Elements<Paragraph>().ToList();
        var first = paras.FirstOrDefault();
        if (first is null) { first = new Paragraph(); cell.Append(first); }
        var look = ValueLook(18);
        foreach (var p in paras.Skip(1)) p.Remove();
        foreach (var r in first.Elements<Run>().ToList()) r.Remove();
        if (value.Length == 0) return;
        foreach (var r in TextRuns(value, look)) first.Append(r);
    }

    // ---------- The sketch ----------

    private static void SetSketch(MainDocumentPart main, TableCell cell, string dataUrl)
    {
        // Take out a sketch Foreman put in before.
        foreach (var d in cell.Descendants<Drawing>().ToList())
        {
            if (d.Descendants<A.Blip>().FirstOrDefault()?.Embed?.Value is { } old)
                try { main.DeletePart(old); } catch { }
            var para = d.Ancestors<Paragraph>().FirstOrDefault();
            d.Parent?.Remove();
            if (para is not null && !para.Descendants<Text>().Any() && para != cell.Elements<Paragraph>().First()) para.Remove();
        }
        if (string.IsNullOrEmpty(dataUrl)) return;
        var m = Regex.Match(dataUrl, @"^data:(image/(png|jpeg|gif|bmp));base64,(.+)$", RegexOptions.Singleline);
        if (!m.Success) return;
        var bytes = Convert.FromBase64String(m.Groups[3].Value);
        var type = m.Groups[2].Value switch { "png" => ImagePartType.Png, "gif" => ImagePartType.Gif, "bmp" => ImagePartType.Bmp, _ => ImagePartType.Jpeg };
        var part = main.AddImagePart(type);
        using (var s = new MemoryStream(bytes)) part.FeedData(s);
        var rid = main.GetIdOfPart(part);

        var (w, h) = ImageSize(bytes);
        // Fit inside the sketch box: about 3.3 in wide and 1.9 in tall on the form.
        const long maxW = (long)(3.3 * 914400), maxH = (long)(1.9 * 914400);
        double scale = Math.Min((double)maxW / Math.Max(1, w), (double)maxH / Math.Max(1, h));
        long cx = (long)(w * scale), cy = (long)(h * scale);
        uint id = (uint)Random.Shared.Next(1000, 1_000_000);

        var drawing = new Drawing(new DW.Inline(
            new DW.Extent { Cx = cx, Cy = cy },
            new DW.EffectExtent { LeftEdge = 0, TopEdge = 0, RightEdge = 0, BottomEdge = 0 },
            new DW.DocProperties { Id = id, Name = "Sketch" },
            new DW.NonVisualGraphicFrameDrawingProperties(new A.GraphicFrameLocks { NoChangeAspect = true }),
            new A.Graphic(new A.GraphicData(
                new PIC.Picture(
                    new PIC.NonVisualPictureProperties(new PIC.NonVisualDrawingProperties { Id = 0, Name = "sketch" }, new PIC.NonVisualPictureDrawingProperties()),
                    new PIC.BlipFill(new A.Blip { Embed = rid }, new A.Stretch(new A.FillRectangle())),
                    new PIC.ShapeProperties(new A.Transform2D(new A.Offset { X = 0, Y = 0 }, new A.Extents { Cx = cx, Cy = cy }),
                                            new A.PresetGeometry(new A.AdjustValueList()) { Preset = A.ShapeTypeValues.Rectangle }))
            ) { Uri = "http://schemas.openxmlformats.org/drawingml/2006/picture" }))
        { DistanceFromTop = 0, DistanceFromBottom = 0, DistanceFromLeft = 0, DistanceFromRight = 0 });

        var p = new Paragraph(new ParagraphProperties(new Justification { Val = JustificationValues.Center }), new Run(drawing));
        cell.Elements<Paragraph>().First().InsertAfterSelf(p);
    }

    /// <summary>Pixel size from a PNG, JPEG, GIF or BMP header, in EMUs at 96 dpi.</summary>
    private static (long W, long H) ImageSize(byte[] b)
    {
        const long emu = 9525;
        try
        {
            if (b.Length > 24 && b[0] == 0x89 && b[1] == 'P')
                return (emu * ((b[16] << 24) | (b[17] << 16) | (b[18] << 8) | b[19]), emu * ((b[20] << 24) | (b[21] << 16) | (b[22] << 8) | b[23]));
            if (b.Length > 10 && b[0] == 'G' && b[1] == 'I')
                return (emu * (b[6] | (b[7] << 8)), emu * (b[8] | (b[9] << 8)));
            if (b.Length > 26 && b[0] == 'B' && b[1] == 'M')
                return (emu * BitConverter.ToInt32(b, 18), emu * Math.Abs(BitConverter.ToInt32(b, 22)));
            if (b.Length > 4 && b[0] == 0xFF && b[1] == 0xD8)
            {
                int i = 2;
                while (i + 9 < b.Length)
                {
                    if (b[i] != 0xFF) { i++; continue; }
                    int marker = b[i + 1], len = (b[i + 2] << 8) | b[i + 3];
                    if (marker is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC)
                        return (emu * ((b[i + 7] << 8) | b[i + 8]), emu * ((b[i + 5] << 8) | b[i + 6]));
                    i += 2 + len;
                }
            }
        }
        catch { }
        return (emu * 400, emu * 240);
    }
}
