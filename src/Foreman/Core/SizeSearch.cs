using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Foreman.Core;

/// <summary>
/// Works out whether what was typed is a tap or drill size (1/4-20, #10-32, M6x1, #7, F drill, 17/64, .201, 5.1 mm)
/// and builds the patterns that find that size written the ways prints and layouts write it.
/// </summary>
public static class SizeSearch
{
    public sealed record Query(string Label, string Kind, List<Regex> Exact, List<Regex> NeedsContext);

    public sealed record Match(int Index, int Length);

    private const RegexOptions Opts = RegexOptions.CultureInvariant | RegexOptions.Compiled;

    // Drill sizes: number drills #1-#80 and letter drills A-Z, in inches.
    private static readonly double[] NumberDrills =
    {
        .2280, .2210, .2130, .2090, .2055, .2040, .2010, .1990, .1960, .1935, .1910, .1890, .1850, .1820, .1800, .1770, .1730, .1695, .1660, .1610,
        .1590, .1570, .1540, .1520, .1495, .1470, .1440, .1405, .1360, .1285, .1200, .1160, .1130, .1110, .1100, .1065, .1040, .1015, .0995, .0980,
        .0960, .0935, .0890, .0860, .0820, .0810, .0785, .0760, .0730, .0700, .0670, .0635, .0595, .0550, .0520, .0465, .0430, .0420, .0410, .0400,
        .0390, .0380, .0370, .0360, .0350, .0330, .0320, .0310, .0292, .0280, .0260, .0250, .0240, .0225, .0210, .0200, .0180, .0160, .0145, .0135,
    };
    private static readonly double[] LetterDrills =
    {
        .234, .238, .242, .246, .250, .257, .261, .266, .272, .277, .281, .290, .295, .302, .316, .323, .332, .339, .348, .358, .368, .377, .386, .397, .404, .413,
    };
    // Coarse pitch for each metric size, so "M6" on a print counts as M6x1.
    private static readonly Dictionary<double, double> MetricCoarse = new()
    {
        [1] = .25, [1.2] = .25, [1.4] = .3, [1.6] = .35, [1.8] = .35, [2] = .4, [2.2] = .45, [2.5] = .45, [3] = .5, [3.5] = .6, [4] = .7, [4.5] = .75,
        [5] = .8, [6] = 1, [7] = 1, [8] = 1.25, [10] = 1.5, [12] = 1.75, [14] = 2, [16] = 2, [18] = 2.5, [20] = 2.5, [22] = 2.5, [24] = 3, [27] = 3,
        [30] = 3.5, [33] = 3.5, [36] = 4, [39] = 4, [42] = 4.5, [45] = 4.5, [48] = 5,
    };
    // Machine screw sizes #0-#12 and their major diameters.
    private static readonly Dictionary<int, double> ScrewSizes = new() { [0] = .060, [1] = .073, [2] = .086, [3] = .099, [4] = .112, [5] = .125, [6] = .138, [8] = .164, [10] = .190, [12] = .216 };

    // A size counts only when it isn't part of a longer number, job number or fraction.
    private const string Before = @"(?<![A-Z0-9_./#-])";
    private const string After = @"(?![\w/]|\.\d)";
    // Words near a bare decimal or fraction that say it's a hole and not a length or bar size.
    private static readonly Regex HoleWords = new(@"DRILL|\bDRL\b|\bDR\b|\bDR\.|Ø|⌀|\bDIA\b|\bDIA\.|\bHOLE|\bTHRU\b|\bTHROUGH\b|\bDEEP\b|\bDP\b|\bC'?BORE|\bCSK|\bSPOT|\bREAM|\bTAP\b", Opts);

    private static readonly Regex BarStock = new(@"\G\s?(?:RD|RND|ROUND|HEX|SQ|SQUARE|BAR|STOCK|FLAT|DIA\.? (?:RD|HEX|BAR))\b", Opts);

    /// <summary>Makes text from a print or layout easy to match: capitals, plain dashes and x's, single spaces.</summary>
    public static string Normalize(string text)
    {
        var sb = new StringBuilder(text.Length);
        bool space = false;
        foreach (var ch0 in text)
        {
            var ch = ch0 switch { '–' or '—' or '‐' or '‑' or '−' => '-', '×' => 'X', '″' or '“' or '”' => '"', '′' or '‘' or '’' => '\'', '⁄' => '/', _ => ch0 };
            if (char.IsWhiteSpace(ch) || ch == '\0') { space = true; continue; }
            if (space && sb.Length > 0) sb.Append(' ');
            space = false;
            sb.Append(char.ToUpperInvariant(ch));
        }
        return sb.ToString();
    }

    /// <summary>The size in <paramref name="typed"/>, or null when it doesn't look like a tap or drill size.</summary>
    public static Query? Parse(string typed)
    {
        var q = Normalize(typed ?? "").Trim();
        if (q.Length == 0) return null;
        // Words people add that don't change the size.
        bool saysTap = Regex.IsMatch(q, @"\bTAPS?\b|\bTHREAD|\bUN[CFS]?\b|\bUNEF\b");
        bool saysDrill = Regex.IsMatch(q, @"\bDRILLS?\b|\bDRL\b|\bDR\b");
        q = Regex.Replace(q, @"\b(TAPS?|THREADS?|DRILLS?|DRL|DR|SIZE|BIT|UNC|UNF|UNEF|UNS|UN|NPT|2B|3B|6H|4H)\b\.?", " ");
        q = Regex.Replace(q, @"\s+", " ").Trim().TrimEnd('-').Trim();
        if (q.Length == 0) return null;
        return Tap(q) ?? Drill(q, saysDrill, saysTap);
    }

    // ---------- Taps ----------

    private static Query? Tap(string q)
    {
        // Metric: M6, M6x1, M 6 X 1.0
        var mm = Regex.Match(q, @"^M\s?(\d{1,2}(?:\.\d)?)(?:\s?X\s?(\d?\.\d{1,2}|\d))?$");
        if (mm.Success)
        {
            var d = Num(mm.Groups[1].Value);
            double? pitch = mm.Groups[2].Success ? Num(mm.Groups[2].Value) : null;
            var dia = NumPattern(d);
            var exact = new List<Regex>();
            if (pitch is { } p)
            {
                exact.Add(new Regex($@"(?<![\w.])M\s?{dia}\s?X\s?{NumPattern(p)}(?![\d]|\.\d)", Opts));
                // A bare "M6" means the coarse pitch.
                if (MetricCoarse.TryGetValue(d, out var coarse) && Math.Abs(coarse - p) < 1e-6)
                    exact.Add(new Regex($@"(?<![\w.])M\s?{dia}(?![\d]|\.\d|\s?X\s?\d|\s?X\s?\.\d)", Opts));
                return new Query($"M{Fmt(d)}x{Fmt(p)} tap", "tap", exact, new());
            }
            exact.Add(new Regex($@"(?<![\w.])M\s?{dia}(?![\d]|\.\d)", Opts));
            return new Query($"M{Fmt(d)} tap", "tap", exact, new());
        }

        // Inch: 1/4-20, #10-32, 10-32, 1-1/8-12, 1-8, .250-20
        var m = Regex.Match(q, @"^(#\s?\d{1,2}|NO\.?\s?\d{1,2}|\d+-\d+/\d+|\d+ \d+/\d+|\d+/\d+|\d?\.\d+|\d{1,2})\s?-\s?(\d{1,2}(?:\.\d)?)$");
        if (!m.Success) return null;
        var majorText = m.Groups[1].Value.Replace(" ", "");
        var tpi = Num(m.Groups[2].Value);
        if (tpi < 4 || tpi > 80) return null;

        string major; string label;
        var screw = Regex.Match(majorText, @"^(?:#|NO\.?)(\d+)$");
        if (screw.Success || (Regex.IsMatch(majorText, @"^\d+$") && int.Parse(majorText, CultureInfo.InvariantCulture) is var n0 && n0 <= 12 && (n0 != 1 || tpi >= 56)))
        {
            var n = int.Parse(screw.Success ? screw.Groups[1].Value : majorText, CultureInfo.InvariantCulture);
            if (!ScrewSizes.ContainsKey(n)) return null;
            major = $@"(?:(?:#|NO\.?)\s?)?{n}";
            label = $"#{n}-{Fmt(tpi)} tap";
        }
        else
        {
            var inches = Inches(majorText);
            if (inches is null || inches <= 0 || inches > 4) return null;
            major = $"(?:{FractionPattern(inches.Value)}|{DecimalPattern(inches.Value)})";
            label = $"{FractionText(inches.Value)}-{Fmt(tpi)} tap";
        }
        var re = new Regex($@"{Before}{major}\s?-\s?{NumPattern(tpi)}(?![\d]|\.\d)", Opts);
        return new Query(label, "tap", new() { re }, new());
    }

    // ---------- Drills ----------

    private static Query? Drill(string q, bool saysDrill, bool saysTap)
    {
        if (saysTap) return null;

        // Number drill: #7, # 7, NO. 7, NO 7, or "7" with the word drill
        var num = Regex.Match(q, @"^(?:#|NO\.?|NUMBER)\s?(\d{1,2})$");
        if (num.Success || (saysDrill && Regex.IsMatch(q, @"^\d{1,2}$")))
        {
            var n = int.Parse(num.Success ? num.Groups[1].Value : q, CultureInfo.InvariantCulture);
            if (n < 1 || n > 80) return null;
            var dec = NumberDrills[n - 1];
            var exact = new List<Regex>
            {
                new($@"{Before}(?:#|NO\.?|NUMBER)\s?{n}(?![\w./]|\s?-\s?\d)", Opts),
                new($@"{Before}{n}\s?DR(?:ILL|L)?\b", Opts),
            };
            return new Query($"#{n} drill ({DecText(dec)})", "drill", exact, new() { DecimalRegex(dec) });
        }

        // Letter drill: F drill, drill F, letter F, "F"
        var let = Regex.Match(q, @"^(?:LETTER\s?)?[""']?([A-Z])[""']?$");
        if (let.Success && (saysDrill || q.StartsWith("LETTER") || q.Contains('"') || q.Contains('\'')))
        {
            var c = let.Groups[1].Value[0];
            var dec = LetterDrills[c - 'A'];
            var exact = new List<Regex>
            {
                new($@"(?<![\w""'])[""']?{c}[""']?\s?DR(?:ILL|L)?\b", Opts),
                new($@"\bDR(?:ILL|L)?\.?\s?[""']?{c}(?![\w])", Opts),
                new($@"\bLETTER\s?[""']?{c}(?![\w])", Opts),
            };
            return new Query($"{c} drill ({DecText(dec)})", "drill", exact, new() { DecimalRegex(dec) });
        }

        // Metric drill: 5.1MM, 5.1 MM
        var mm = Regex.Match(q, @"^(\d{1,2}(?:\.\d{1,2})?)\s?MM$");
        if (mm.Success)
        {
            var d = Num(mm.Groups[1].Value);
            if (d <= 0) return null;
            var re = new Regex($@"(?<![\w.])(?:Ø|⌀)?\s?{NumPattern(d)}\s?MM\b", Opts);
            return new Query($"{Fmt(d)} mm drill", "drill", new(), new() { re });
        }

        // Fraction: 17/64, 1-1/8, 1 1/8
        if (Regex.IsMatch(q, @"^(\d+[- ])?\d+/\d+$"))
        {
            var inches = Inches(q.Replace(' ', '-'));
            if (inches is null || inches <= 0 || inches > 4) return null;
            var frac = new Regex($@"{Before}{FractionPattern(inches.Value)}(?![\w/]|\.\d|\s?-\s?\d)", Opts);
            return new Query($"{FractionText(inches.Value)} drill ({DecText(inches.Value)})", "drill", new(), new() { frac, DecimalRegex(inches.Value) });
        }

        // Decimal: .201, 0.201 (named after the drill it is, when it is one)
        if (Regex.IsMatch(q, @"^0?\.\d{2,4}$"))
        {
            var v = Num(q);
            var exact = new List<Regex>();
            var ctx = new List<Regex> { DecimalRegex(v) };
            string? name = null;
            for (int i = 0; i < NumberDrills.Length && name is null; i++)
                if (Math.Abs(NumberDrills[i] - v) < 0.00051) { name = $"#{i + 1}"; exact.Add(new Regex($@"{Before}(?:#|NO\.?)\s?{i + 1}(?![\w./]|\s?-\s?\d)", Opts)); }
            for (int i = 0; i < LetterDrills.Length && name is null; i++)
                if (Math.Abs(LetterDrills[i] - v) < 0.00051) { var c = (char)('A' + i); name = c.ToString(); exact.Add(new Regex($@"(?<![\w""'])[""']?{c}[""']?\s?DR(?:ILL|L)?\b", Opts)); }
            if (name is null)
                for (int n = 1; n <= 256 && name is null; n++)
                    if (Math.Abs(n / 256.0 - v) < 0.00051) { name = FractionText(n / 256.0); ctx.Add(new Regex($@"{Before}{FractionPattern(n / 256.0)}(?![\w/]|\.\d|\s?-\s?\d)", Opts)); }
            return new Query(name is null ? $"{DecText(v)} drill" : $"{name} drill ({DecText(v)})", "drill", exact, ctx);
        }
        return null;
    }

    // ---------- Matching ----------

    /// <summary>Every place the size shows up in the (normalized) text.</summary>
    public static List<Match> Find(Query q, string text)
    {
        var hits = new List<Match>();
        foreach (var re in q.Exact)
            foreach (System.Text.RegularExpressions.Match m in re.Matches(text)) hits.Add(new Match(m.Index, m.Length));
        foreach (var re in q.NeedsContext)
            foreach (System.Text.RegularExpressions.Match m in re.Matches(text))
            {
                // "1/4 RD BRASS" is bar stock, not a hole.
                if (BarStock.IsMatch(text, m.Index + m.Length)) continue;
                int from = Math.Max(0, m.Index - 22), to = Math.Min(text.Length, m.Index + m.Length + 22);
                if (HoleWords.IsMatch(text.Substring(from, to - from))) hits.Add(new Match(m.Index, m.Length));
            }
        return hits.GroupBy(h => h.Index).Select(g => g.First()).OrderBy(h => h.Index).ToList();
    }

    /// <summary>A short piece of text around a hit, and where the hit sits in it.</summary>
    public static (string Text, int At, int Length) Snippet(string text, Match m, int around = 45)
    {
        int from = Math.Max(0, m.Index - around), to = Math.Min(text.Length, m.Index + m.Length + around);
        while (from > 0 && from > m.Index - around - 12 && text[from - 1] != ' ') from--;
        while (to < text.Length && to < m.Index + m.Length + around + 12 && text[to] != ' ') to++;
        var s = text[from..to];
        int at = m.Index - from;
        if (from > 0) { s = "…" + s; at++; }
        if (to < text.Length) s += "…";
        return (s, at, m.Length);
    }

    // ---------- Number helpers ----------

    private static double Num(string s) => double.Parse(s.StartsWith('.') ? "0" + s : s, CultureInfo.InvariantCulture);

    private static double? Inches(string s)
    {
        s = s.Replace(" ", "");
        var mixed = Regex.Match(s, @"^(\d+)-(\d+)/(\d+)$");
        if (mixed.Success) { var den = Num(mixed.Groups[3].Value); return den == 0 ? null : Num(mixed.Groups[1].Value) + Num(mixed.Groups[2].Value) / den; }
        var frac = Regex.Match(s, @"^(\d+)/(\d+)$");
        if (frac.Success) { var den = Num(frac.Groups[2].Value); return den == 0 ? null : Num(frac.Groups[1].Value) / den; }
        if (Regex.IsMatch(s, @"^\d*\.?\d+$")) return Num(s);
        return null;
    }

    /// <summary>"6" also matches "6.0"; "1.25" also matches "1.250".</summary>
    private static string NumPattern(double v)
    {
        var t = Fmt(v);
        if (!t.Contains('.')) return $@"{t}(?:\.0+)?";
        if (t.StartsWith("0.")) return $@"0?{Regex.Escape(t[1..])}0*";
        return Regex.Escape(t) + "0*";
    }

    private static string Fmt(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

    private static string DecText(double v)
    {
        var s = v.ToString("0.0000", CultureInfo.InvariantCulture).TrimEnd('0');
        while (s.Length - s.IndexOf('.') - 1 < 3) s += "0";
        return v < 1 ? s[1..] : s;
    }

    /// <summary>A decimal as prints write it: .201, 0.201, .2010, and the 3-place rounding of a 4-place size (.2656 → .266).</summary>
    private static string DecimalPattern(double v)
    {
        var forms = new HashSet<string>();
        var four = v.ToString("0.0000", CultureInfo.InvariantCulture);
        var three = v.ToString("0.000", CultureInfo.InvariantCulture);
        forms.Add(four.TrimEnd('0'));
        forms.Add(three.TrimEnd('0'));
        var alts = new List<string>();
        foreach (var f in forms)
        {
            var t = f.TrimEnd('.');
            if (!t.Contains('.')) { alts.Add($@"{t}(?:\.0*)?"); continue; }
            var whole = t[..t.IndexOf('.')];
            var dec = t[(t.IndexOf('.') + 1)..];
            alts.Add(whole == "0" ? $@"0?\.{dec}0*" : $@"{whole}\.{dec}0*");
        }
        return "(?:" + string.Join("|", alts.Distinct()) + ")";
    }

    private static Regex DecimalRegex(double v) => new($@"{Before}{DecimalPattern(v)}(?![\d/]|\s?-\s?\d)", Opts);

    private static (int Whole, int Num, int Den) Fraction(double v)
    {
        int whole = (int)Math.Floor(v + 1e-9);
        var rest = v - whole;
        for (int den = 2; den <= 256; den *= 2)
        {
            var n = rest * den;
            if (Math.Abs(n - Math.Round(n)) < 1e-6) return (whole, (int)Math.Round(n), den);
        }
        return (whole, 0, 0);
    }

    private static string FractionText(double v)
    {
        var (w, n, d) = Fraction(v);
        if (d == 0 || n == 0) return d == 0 ? DecText(v) : w.ToString(CultureInfo.InvariantCulture);
        return w > 0 ? $"{w}-{n}/{d}" : $"{n}/{d}";
    }

    /// <summary>17/64 as prints write it; 1-1/8 also as "1 1/8".</summary>
    private static string FractionPattern(double v)
    {
        var (w, n, d) = Fraction(v);
        if (d == 0) return DecimalPattern(v);
        if (n == 0) return $@"{w}(?!\s?-?\s?\d+/)";
        return w > 0 ? $@"{w}(?:-|\s)?\s?{n}/{d}" : $@"{n}/{d}";
    }
}
