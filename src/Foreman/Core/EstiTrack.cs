using System.Text.RegularExpressions;

namespace Foreman.Core;

/// <summary>A table in the EstiTrack data folder, for the page that lets the shop pick which ones hold the POs.</summary>
public sealed record EstiTable(string Name, string Path, int Records, IReadOnlyList<string> Fields, string Modified);

/// <summary>A column shown in the PO list: the table's field and a name people can read.</summary>
public sealed record EstiColumn(string Field, string Label, string Kind, bool Extra = false);

/// <summary>Everything the Purchase Orders page shows in its list.</summary>
public sealed class PoList
{
    public string Folder { get; init; } = "";
    public string HeaderTable { get; init; } = "";
    public string LineTable { get; init; } = "";
    public string PoField { get; init; } = "";
    public List<EstiColumn> Columns { get; init; } = new();
    public List<List<string>> Rows { get; init; } = new();
    public List<int> Records { get; init; } = new();
    /// <summary>For each row, its items one per line (part number, description, job), so a search finds a PO by what was ordered.</summary>
    public List<string> ItemText { get; init; } = new();
    public int Total { get; init; }
    /// <summary>How many days back the list goes (31 for the past month), or 0 when it holds every PO.</summary>
    public int Days { get; init; }
    public string ReadAt { get; init; } = "";
}

/// <summary>One PO opened from the list: every field on the PO and its lines.</summary>
public sealed class PoDetail
{
    public string Po { get; init; } = "";
    public List<(string Label, string Field, string Value)> Fields { get; init; } = new();
    public List<EstiColumn> LineColumns { get; init; } = new();
    public List<List<string>> Lines { get; init; } = new();
}

/// <summary>
/// Reads purchase orders out of Visual EstiTrack's FoxPro tables. Nothing is ever written: the tables are opened read-only
/// and shared, so EstiTrack keeps working. EstiTrack's own table names aren't published, so Foreman looks for the tables
/// that look like PO headers and PO lines by their names and columns; the shop can pick them by hand if the guess is wrong.
/// </summary>
public sealed class EstiTrackReader
{
    private const int MaxRows = 20000;

    // Cached tables, so the list opens straight away and is only read again when EstiTrack changes the file.
    private readonly Dictionary<string, (DateTime Stamp, FoxProTable Table, List<FoxRecord> Records)> _cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Every FoxPro table in the folder (and one folder down, where EstiTrack setups often keep DATA).</summary>
    public static List<EstiTable> ListTables(string folder)
    {
        var list = new List<EstiTable>();
        foreach (var path in TableFiles(folder))
        {
            try
            {
                var t = FoxProTable.Open(path);
                list.Add(new EstiTable(Rel(folder, path), path, t.RecordCount, t.Fields.Select(f => f.Name).ToList(), t.LastWrite.ToString("g")));
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                Log.Warn($"EstiTrack: skipped {path}: {ex.Message}");
            }
        }
        return list.OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static IEnumerable<string> TableFiles(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) yield break;
        foreach (var f in Directory.EnumerateFiles(folder, "*.dbf")) yield return f;
        IEnumerable<string> subs;
        try { subs = Directory.EnumerateDirectories(folder).ToList(); } catch (UnauthorizedAccessException) { yield break; }
        foreach (var d in subs)
        {
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(d, "*.dbf").ToList(); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            foreach (var f in files) yield return f;
        }
    }

    private static string Rel(string folder, string path) => System.IO.Path.GetRelativePath(folder, path) is var r && r.EndsWith(".dbf", StringComparison.OrdinalIgnoreCase) ? r[..^4] : r;

    // ---------- Finding the PO tables ----------

    private static readonly Regex PoNumber = new(@"^(PO|P_O|PUR|PURCH|PURORD|PORD)_?(NO|NUM|NUMB|NUMBER|NBR|ID)?$|^PO_?#$|^PONO\d?$", RegexOptions.IgnoreCase);
    private static readonly Regex Vendor = new(@"VEND|SUPP|VNDR|^VEN", RegexOptions.IgnoreCase);
    private static readonly Regex Qty = new(@"QTY|QUAN|ORDQ|^QORD", RegexOptions.IgnoreCase);
    private static readonly Regex Item = new(@"PART|ITEM|MATL|MATER|DESC|STOCK", RegexOptions.IgnoreCase);
    private static readonly Regex LineName = new(@"LIN|DET|DTL|ITEM|ITM|ITEMS?$", RegexOptions.IgnoreCase);
    private static readonly Regex PoName = new(@"^PO|PURCH|PURORD|^PUR", RegexOptions.IgnoreCase);

    /// <summary>
    /// EstiTrack starts every column of a table with the same few letters (PO_PO_NUM, PO_SUPP_NA, PO_DUE_DAT in the PO table).
    /// Returns that start ("PO_") when most columns share it, so the rest of the name can be matched and shown.
    /// </summary>
    public static string Prefix(IEnumerable<string> fields)
    {
        var list = fields.ToList();
        if (list.Count < 3) return "";
        var best = list.Select(f => Regex.Match(f, @"^[A-Za-z0-9]{1,4}_")).Where(m => m.Success).GroupBy(m => m.Value.ToUpperInvariant())
            .OrderByDescending(g => g.Count()).FirstOrDefault();
        return best is not null && best.Count() >= list.Count * 0.6 ? best.Key : "";
    }

    /// <summary>A column's name without the table's shared start: PO_SUPP_NA → SUPP_NA.</summary>
    public static string Core(string field, string prefix) =>
        prefix.Length > 0 && field.Length > prefix.Length && field.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? field[prefix.Length..] : field;

    /// <summary>The field that holds the PO number, or null.</summary>
    public static string? FindPoField(IEnumerable<string> fields)
    {
        var list = fields.ToList();
        var prefix = Prefix(list);
        return list.FirstOrDefault(f => PoNumber.IsMatch(Core(f, prefix)))
            ?? list.FirstOrDefault(f => PoNumber.IsMatch(f))
            ?? list.FirstOrDefault(f => Regex.IsMatch(f, @"PO_?(NUM|NO\b|NO$|NBR)", RegexOptions.IgnoreCase))
            ?? list.FirstOrDefault(f => f.StartsWith("PO", StringComparison.OrdinalIgnoreCase) && Regex.IsMatch(f, "NO|NUM|NBR|#", RegexOptions.IgnoreCase));
    }

    /// <summary>Guesses the PO header table and the PO lines table from the names and columns of the folder's tables.</summary>
    public static (EstiTable? Header, EstiTable? Lines) Guess(IReadOnlyList<EstiTable> tables)
    {
        int HeaderScore(EstiTable t)
        {
            var name = System.IO.Path.GetFileName(t.Name);
            if (FindPoField(t.Fields) is null) return -1;
            var s = 0;
            if (PoName.IsMatch(name)) s += 4;
            if (LineName.IsMatch(name)) s -= 3;
            if (Regex.IsMatch(name, "HEAD|HDR|MAST|MSTR|^PO$|^POS$|^PURCH(ASE)?$|^PORDER", RegexOptions.IgnoreCase)) s += 3;
            if (t.Fields.Any(f => Vendor.IsMatch(f))) s += 3;
            if (t.Fields.Any(f => Regex.IsMatch(f, "DATE|DT$", RegexOptions.IgnoreCase))) s += 1;
            if (t.Fields.Any(f => Qty.IsMatch(f))) s -= 1;
            if (Regex.IsMatch(name, "HIST|OLD|BAK|TMP|TEMP|ARCH", RegexOptions.IgnoreCase)) s -= 2;
            return s;
        }
        int LineScore(EstiTable t)
        {
            var name = System.IO.Path.GetFileName(t.Name);
            if (FindPoField(t.Fields) is null) return -1;
            var s = 0;
            if (PoName.IsMatch(name)) s += 3;
            if (LineName.IsMatch(name)) s += 4;
            if (t.Fields.Any(f => Qty.IsMatch(f))) s += 3;
            if (t.Fields.Any(f => Item.IsMatch(f))) s += 2;
            if (t.Fields.Any(f => Regex.IsMatch(f, "LINE|LN|SEQ", RegexOptions.IgnoreCase))) s += 2;
            if (Regex.IsMatch(name, "HIST|OLD|BAK|TMP|TEMP|ARCH", RegexOptions.IgnoreCase)) s -= 2;
            return s;
        }
        var header = tables.Where(t => HeaderScore(t) >= 4).OrderByDescending(HeaderScore).ThenByDescending(t => t.Records).FirstOrDefault();
        var lines = tables.Where(t => t != header && LineScore(t) >= 5).OrderByDescending(LineScore).ThenByDescending(t => t.Records).FirstOrDefault();
        return (header, lines);
    }

    // ---------- Reading ----------

    private List<FoxRecord> Records(string path, out FoxProTable table)
    {
        var stamp = File.GetLastWriteTimeUtc(path);
        if (_cache.TryGetValue(path, out var c) && c.Stamp == stamp) { table = c.Table; return c.Records; }
        table = FoxProTable.Open(path);
        var recs = table.Read().ToList();
        _cache[path] = (stamp, table, recs);
        return recs;
    }

    private static string? ResolvePath(string folder, string table) =>
        string.IsNullOrWhiteSpace(table) ? null : System.IO.Path.Combine(folder, table + ".dbf") is var p && File.Exists(p) ? p : null;

    /// <summary>The PO list: newest first, with the columns people look for.</summary>
    public PoList Load(string folder, string headerTable, string lineTable, int days = 0)
    {
        folder = folder.Trim();
        if (string.IsNullOrWhiteSpace(folder)) throw new EstiTrackException("Pick EstiTrack's data folder first.");
        if (!Directory.Exists(folder)) throw new EstiTrackException($"Can't reach {folder}. Is the server on and the drive connected?");

        string? hPath = ResolvePath(folder, headerTable), lPath = ResolvePath(folder, lineTable);
        if (hPath is null)
        {
            var tables = ListTables(folder);
            if (tables.Count == 0) throw new EstiTrackException($"There are no EstiTrack tables (.dbf files) in {folder}.");
            var (h, l) = Guess(tables);
            if (h is null) throw new EstiTrackException("Foreman couldn't tell which table holds the POs. Pick it from the list of tables.");
            hPath = h.Path; headerTable = h.Name;
            if (lPath is null && l is not null) { lPath = l.Path; lineTable = l.Name; }
        }
        else if (lPath is null && string.IsNullOrWhiteSpace(lineTable))
        {
            // The PO table was picked by hand but the lines weren't: still look for them.
            var (_, l) = Guess(ListTables(folder).Where(t => !string.Equals(t.Path, hPath, StringComparison.OrdinalIgnoreCase)).ToList());
            if (l is not null) { lPath = l.Path; lineTable = l.Name; }
        }

        var recs = Records(hPath, out var table);
        var fields = table.Fields.Select(f => f.Name).ToList();
        var po = FindPoField(fields) ?? fields.FirstOrDefault() ?? "";
        var columns = PickColumns(table.Fields, po);
        // The PO's own date, not a due date: an old PO with a late due date shouldn't sit at the top.
        var date = columns.Skip(1).Take(1).FirstOrDefault(c => c.Kind == "date")?.Field ?? columns.FirstOrDefault(c => c.Kind == "date")?.Field;

        // Newest first: by PO date when there is one, then by the order EstiTrack added them.
        IEnumerable<FoxRecord> ordered = date is null
            ? recs.AsEnumerable().Reverse()
            : recs.OrderByDescending(r => r[date] as DateTime? ?? DateTime.MinValue).ThenByDescending(r => PoSortKey(r.Text(po))).ThenByDescending(r => r.Number);
        // Only the recent ones unless the whole list is asked for: the page opens faster on a slow shop PC.
        if (days > 0 && date is not null)
        {
            var since = DateTime.Today.AddDays(-days);
            ordered = ordered.Where(r => r[date] is DateTime d && d >= since);
        }
        else days = 0;
        var shown = ordered.Take(MaxRows).ToList();

        // What each PO ordered, for searching by part, description or job number.
        var itemText = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (lPath is not null)
        {
            try
            {
                var lines = Records(lPath, out var lt);
                var lnames = lt.Fields.Select(f => f.Name).ToList();
                var lp = Prefix(lnames);
                var lpo = FindPoField(lnames);
                var words = lt.Fields.Where(f => f.Type is 'C' && LineRank(Core(f.Name, lp)) is >= 0 and <= 4).Select(f => f.Name).ToList();
                if (lpo is not null)
                    foreach (var g in lines.GroupBy(r => PoKey(r.Text(lpo))))
                        itemText[g.Key] = string.Join("\n", g.Select(r => string.Join("  ", words.Select(w => r.Text(w)).Where(v => v.Length > 0))).Where(v => v.Length > 0).Distinct());
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException) { Log.Warn($"EstiTrack: couldn't read the PO items for searching: {ex.Message}"); }
        }

        return new PoList
        {
            Folder = folder, HeaderTable = headerTable, LineTable = lPath is null ? "" : lineTable, PoField = po,
            Columns = columns, Rows = shown.Select(r => columns.Select(c => r.Text(c.Field)).ToList()).ToList(),
            Records = shown.Select(r => r.Number).ToList(),
            ItemText = shown.Select(r => itemText.TryGetValue(PoKey(r.Text(po)), out var t) ? t : "").ToList(), Total = recs.Count, Days = days, ReadAt = DateTime.Now.ToString("h:mm tt"),
        };
    }

    /// <summary>One PO: all its fields, and the lines with the same PO number.</summary>
    public PoDetail Detail(string folder, string headerTable, string lineTable, int record)
    {
        var hPath = ResolvePath(folder.Trim(), headerTable) ?? throw new EstiTrackException("The PO table isn't there any more. Refresh the list.");
        var recs = Records(hPath, out var table);
        var rec = recs.FirstOrDefault(r => r.Number == record) ?? throw new EstiTrackException("That PO isn't in EstiTrack any more. Refresh the list.");
        var po = FindPoField(table.Fields.Select(f => f.Name)) ?? table.Fields[0].Name;
        var number = rec.Text(po);
        var hp = Prefix(table.Fields.Select(f => f.Name));

        var detail = new PoDetail
        {
            Po = number,
            Fields = table.Fields.Select(f => (Label(f.Name, hp), f.Name, rec.Text(f.Name))).Where(x => x.Item3.Length > 0).ToList(),
        };

        if (ResolvePath(folder.Trim(), lineTable) is { } lPath)
        {
            var lines = Records(lPath, out var lt);
            var lpo = FindPoField(lt.Fields.Select(f => f.Name)) ?? po;
            var lp = Prefix(lt.Fields.Select(f => f.Name));
            var mine = lines.Where(r => SamePo(r.Text(lpo), number)).ToList();
            // Only the columns that have something in them on this PO. The ones people read (line, part, description,
            // quantities, price, due) come first; EstiTrack's bookkeeping columns are marked Extra and shown on request.
            var cols = lt.Fields.Where(f => !f.Name.Equals(lpo, StringComparison.OrdinalIgnoreCase) && (Qty.IsMatch(f.Name) && LineRank(Core(f.Name, lp)) >= 0 ? mine.Any(r => r.Text(f.Name).Length > 0) : mine.Any(r => r.Text(f.Name) is { Length: > 0 } v && v is not ("0" or "0.00"))))
                .Select(f => (f, rank: LineRank(Core(f.Name, lp))))
                .OrderBy(x => x.rank < 0 ? 1 : 0).ThenBy(x => x.rank < 0 ? 0 : x.rank)
                .Select(x => new EstiColumn(x.f.Name, Label(x.f.Name, lp), Kind(x.f), Extra: x.rank < 0)).ToList();
            var rows = mine.Select(r => cols.Select(c => r.Text(c.Field)).ToList()).ToList();

            // The shop starts an item's description with the job it's for ("2413 5/16 SOLID CARBIDE 2 FLUTE").
            // When EstiTrack has no job column filled in, that number becomes the Job # column.
            var desc = cols.FindIndex(c => LineRank(Core(c.Field, lp)) == 2);
            var hasJob = cols.Any(c => LineRank(Core(c.Field, lp)) == 3);
            if (desc >= 0 && !hasJob && rows.Any(r => JobAtStart.IsMatch(r[desc])))
            {
                var at = cols.FindIndex(c => LineRank(Core(c.Field, lp)) is < 0 or > 1);
                if (at < 0) at = cols.Count;
                cols.Insert(at, new EstiColumn("", "Job #", "text"));
                foreach (var r in rows) r.Insert(at, JobAtStart.Match(r[desc]) is { Success: true } m ? m.Groups[1].Value : "");
            }
            detail.LineColumns.AddRange(cols);
            detail.Lines.AddRange(rows);
        }
        return detail;
    }

    // ---------- Columns and names ----------

    private static readonly (Regex Match, string Kind)[] Wanted =
    {
        (new(@"^(PO|ORD|ORDER|ISSUE|ISS|ENTER|ENT)_?(DATE|DT)$|^PODATE$|^DATE$|^PO_?DT$", RegexOptions.IgnoreCase), "date"),
        (new(@"^VEND.*NAME$|^VNAME$|^SUPP.*NAME?$|^SUPP_?NA$|^VEND_?NA$|^VENDNM$|^NAME$", RegexOptions.IgnoreCase), "text"),
        (new(@"^(VEND|VENDOR|VNDR|SUPP|SUPPLIER)(_?(NO|NUM|ID|CODE|CD|CO))?$|^VENNO$|^VENDNO$", RegexOptions.IgnoreCase), "text"),
        (new(@"^(DUE|REQ|REQD|PROM|NEED|DEL|DELIV|SHIP)_?(DATE|DT|BY)?$|DUE_?D", RegexOptions.IgnoreCase), "date"),
        (new(@"^(BUYER|ORDBY|ORDERED_?BY|PURCH_?BY|ENTBY|BY)$", RegexOptions.IgnoreCase), "text"),
        (new(@"^(STATUS|STAT|CLOSED|OPEN|COMPLETE|CLOSE_?FLG|POSTAT)$", RegexOptions.IgnoreCase), "text"),
        (new(@"^(TOTAL|POTOTAL|TOT_?AMT|AMOUNT|AMT|PO_?AMT|TOTAMT|EXT_?TOT)$", RegexOptions.IgnoreCase), "money"),
    };

    private static List<EstiColumn> PickColumns(IReadOnlyList<FoxField> fields, string po)
    {
        var prefix = Prefix(fields.Select(f => f.Name));
        var cols = new List<EstiColumn> { new(po, "PO #", "text") };
        foreach (var (match, kind) in Wanted)
        {
            var f = fields.FirstOrDefault(x => match.IsMatch(Core(x.Name, prefix)) && cols.All(c => !c.Field.Equals(x.Name, StringComparison.OrdinalIgnoreCase)));
            if (f is not null) cols.Add(new EstiColumn(f.Name, Label(f.Name, prefix), kind == "text" ? Kind(f) : kind));
        }
        // Nothing recognized: show the table's first few columns, so the list still means something.
        if (cols.Count < 3)
            foreach (var f in fields.Where(x => x.Type is 'C' or 'D' or 'T' or 'N' or 'Y' && cols.All(c => !c.Field.Equals(x.Name, StringComparison.OrdinalIgnoreCase))).Take(6 - cols.Count))
                cols.Add(new EstiColumn(f.Name, Label(f.Name, prefix), Kind(f)));
        return cols;
    }

    private static string Kind(FoxField f) => f.Type switch { 'D' or 'T' => "date", 'N' or 'F' or 'I' or 'B' => "number", 'Y' => "money", 'M' => "memo", _ => "text" };

    private static readonly Dictionary<string, string> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        ["PONO"] = "PO #", ["PONUM"] = "PO #", ["PO_NO"] = "PO #", ["PO"] = "PO #", ["PONUMBER"] = "PO #", ["PO_NUM"] = "PO #",
        ["PODATE"] = "PO date", ["PO_DATE"] = "PO date", ["ORDDATE"] = "Ordered", ["ORD_DATE"] = "Ordered", ["DATE"] = "Date",
        ["VENDNO"] = "Vendor", ["VENDOR"] = "Vendor", ["VEND_NO"] = "Vendor", ["VENDID"] = "Vendor", ["VEND"] = "Vendor", ["VENNO"] = "Vendor",
        ["VENDNAME"] = "Vendor name", ["VNAME"] = "Vendor name", ["VEND_NAME"] = "Vendor name", ["NAME"] = "Name",
        ["DUEDATE"] = "Due", ["DUE_DATE"] = "Due", ["DUE"] = "Due", ["REQDATE"] = "Required", ["REQ_DATE"] = "Required", ["PROMDATE"] = "Promised",
        ["SHIPDATE"] = "Ship date", ["DELDATE"] = "Delivery", ["BUYER"] = "Buyer", ["ORDBY"] = "Ordered by", ["STATUS"] = "Status", ["CLOSED"] = "Closed",
        ["TOTAL"] = "Total", ["POTOTAL"] = "Total", ["AMOUNT"] = "Amount", ["AMT"] = "Amount",
        ["QTY"] = "Qty", ["QTYORD"] = "Qty ordered", ["QTY_ORD"] = "Qty ordered", ["ORDQTY"] = "Qty ordered", ["QTYREC"] = "Qty received", ["QTY_REC"] = "Qty received",
        ["RECQTY"] = "Qty received", ["QTYRCV"] = "Qty received", ["PARTNO"] = "Part #", ["PART_NO"] = "Part #", ["PARTNUM"] = "Part #", ["PART"] = "Part #",
        ["ITEM"] = "Item", ["ITEMNO"] = "Item #", ["DESC"] = "Description", ["DESCRIP"] = "Description", ["DESCR"] = "Description", ["DESCRIPTION"] = "Description",
        ["PRICE"] = "Price", ["UNITPRICE"] = "Unit price", ["UPRICE"] = "Unit price", ["COST"] = "Cost", ["UNIT"] = "Unit", ["UM"] = "Unit", ["UOM"] = "Unit",
        ["LINE"] = "Line", ["LINENO"] = "Line", ["LINE_NO"] = "Line", ["JOBNO"] = "Job #", ["JOB"] = "Job #", ["JOB_NO"] = "Job #", ["ORDERNO"] = "Order #",
        ["SONO"] = "Shop order", ["NOTES"] = "Notes", ["NOTE"] = "Notes", ["MEMO"] = "Notes", ["COMMENTS"] = "Comments", ["TERMS"] = "Terms", ["SHIPVIA"] = "Ship via",
        ["PO_NUM"] = "PO #", ["PO_NO"] = "PO #", ["PO_DATE"] = "PO date", ["DUE_DAT"] = "Due", ["DUE_DATE"] = "Due", ["PRINT_D"] = "Printed",
        ["SUPP_CO"] = "Supplier code", ["SUPP_NA"] = "Supplier", ["SUPP_NAM"] = "Supplier", ["SHIP_VI"] = "Ship via", ["PAY_TER"] = "Terms",
        ["COMP_NA"] = "Ship to", ["ADDRESS"] = "Ship to address", ["ADDRES2"] = "Ship to city", ["SP_AD1"] = "Supplier address", ["SP_AD2"] = "Supplier city",
        ["SP_AD3"] = "Supplier address 3", ["CUR_COD"] = "Currency", ["CUR_RAT"] = "Exchange rate", ["TAX_EXE"] = "Tax exempt", ["DOCKTOS"] = "Dock to stock",
        ["BATCH"] = "Batch", ["QTY_ORD"] = "Qty ordered", ["QTY_REC"] = "Qty received", ["QTY_RCV"] = "Qty received", ["UNIT_PR"] = "Unit price", ["EXT_PR"] = "Extended",
        ["PART_NO"] = "Part #", ["PART_NU"] = "Our part #", ["SUPP_PA"] = "Part #", ["SUPP_PART"] = "Part #", ["DESC"] = "Description", ["LINE_NO"] = "Line", ["ITEM_NO"] = "Item #", ["JOB_NO"] = "Job #", ["REQ_DAT"] = "Required",
        ["LINE_NU"] = "Line", ["TRAN_TY"] = "Type", ["ORDER_N"] = "Order #", ["DIST_CO"] = "Distribution", ["QTY_SHI"] = "Qty received", ["QTY_CON"] = "Qty con.",
        ["UNIT_TY"] = "Unit", ["EXT_PRI"] = "Extended", ["REXT_PR"] = "Received ext.", ["NOTE_FL"] = "Has note", ["INVENT_"] = "Inventory", ["RAW_MAT"] = "Raw material",
        ["REL_NUM"] = "Release", ["OP_NUM"] = "Op", ["GL_NUM"] = "GL #", ["MARKUP"] = "Markup", ["EXT_DES"] = "More description", ["PRICEUO"] = "Price unit",
        ["FRT_FAC"] = "Freight factor", ["TE"] = "T/E", ["TAX_RAT"] = "Tax rate", ["DISCOUN"] = "Discount", ["WEIGHT"] = "Weight",
        ["NET_AMT"] = "Net", ["TAXES"] = "Taxes", ["TOT_AMT"] = "Total", ["REC_DAT"] = "Received", ["CONTACT"] = "Contact", ["INV_NUM"] = "Invoice #", ["INV_DAT"] = "Invoice date",
        ["RFQ"] = "RFQ", ["PLANNER"] = "Planner", ["TYPE"] = "Type", ["BLANKET"] = "Blanket", ["APPR_ST"] = "Approval", ["APPR_DA"] = "Approved", ["APPR_ME"] = "Approved by",
        ["FOB"] = "FOB", ["CONFIRM"] = "Confirm to", ["CONTACT"] = "Contact", ["PHONE"] = "Phone", ["EXTPRICE"] = "Extended", ["EXT"] = "Extended",
    };

    /// <summary>A readable name for a field: PODATE → PO date, PO_SUPP_NA → Supplier (with the table's "PO_" start left off).</summary>
    public static string Label(string field, string prefix = "")
    {
        var core = Core(field, prefix);
        if (Names.TryGetValue(core, out var n) || Names.TryGetValue(field, out n)) return n;
        var s = core.Replace('_', ' ').Trim().ToLowerInvariant();
        s = Regex.Replace(s, @"\bpo\b", "PO");
        return s.Length == 0 ? field : char.ToUpperInvariant(s[0]) + s[1..];
    }

    private static readonly Regex[] LineOrder =
    {
        new(@"^(LINE|LINE_?NU?M?|LINE_?NO|LN|SEQ)$", RegexOptions.IgnoreCase),
        new(@"^(SUPP_?PA|SUPP_?PART|VEND_?PA|PART|PART_?(NU|NUM|NO)|ITEM|ITEM_?NO)$", RegexOptions.IgnoreCase),
        new(@"^(DESC|DESCR|DESCRIP|DESCRIPTION|EXT_?DES)$", RegexOptions.IgnoreCase),
        new(@"^(ORDER_?N|ORDER_?NO|JOB|JOB_?NO|SO_?NUM)$", RegexOptions.IgnoreCase),
        new(@"^(OP_?NUM|OP_?NO)$", RegexOptions.IgnoreCase),
        new(@"^QTY_?ORD", RegexOptions.IgnoreCase),
        new(@"^QTY_?(SHI|REC|RCV)", RegexOptions.IgnoreCase),
        new(@"^(UNIT_?TY|UM|UOM|UNIT)$", RegexOptions.IgnoreCase),
        new(@"^(UNIT_?PR|PRICE|UNITPRICE|COST)$", RegexOptions.IgnoreCase),
        new(@"^(EXT_?PRI?|EXTPRICE|EXT)$", RegexOptions.IgnoreCase),
        new(@"^(DATE|DUE|DUE_?DAT|DUE_?DATE|REQ_?DAT|PROM_?DA)$", RegexOptions.IgnoreCase),
        new(@"^(NOTE|NOTES)$", RegexOptions.IgnoreCase),
    };

    /// <summary>Where a PO line column goes, or -1 for EstiTrack's own bookkeeping columns (GL number, tax, freight, ids).</summary>
    private static int LineRank(string core)
    {
        for (var i = 0; i < LineOrder.Length; i++) if (LineOrder[i].IsMatch(core)) return i;
        return -1;
    }

    /// <summary>A job number at the start of an item's description: 3 to 6 digits, maybe a letter (569a), then a space.</summary>
    private static readonly Regex JobAtStart = new(@"^\s*(\d{3,6}[A-Za-z]?)\s+\S", RegexOptions.Compiled);

    /// <summary>A PO number to look up by: leading zeros and spaces don't matter.</summary>
    private static string PoKey(string po) { var t = po.Trim(); return long.TryParse(t, out var n) ? n.ToString() : t.ToUpperInvariant(); }

    /// <summary>PO numbers match whether or not one side has EstiTrack's leading zeros (0038395 and 38395).</summary>
    private static bool SamePo(string a, string b) =>
        string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase)
        || (long.TryParse(a.Trim(), out var x) && long.TryParse(b.Trim(), out var y) && x == y);

    private static string PoSortKey(string po) => long.TryParse(po.Trim(), out var n) ? n.ToString("D20") : po;
}

/// <summary>A problem with EstiTrack's data that the page shows as it is.</summary>
public sealed class EstiTrackException(string message) : Exception(message);
