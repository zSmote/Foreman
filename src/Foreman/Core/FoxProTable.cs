using System.Globalization;
using System.Text;

namespace Foreman.Core;

/// <summary>One column of a FoxPro / dBase table.</summary>
public sealed record FoxField(string Name, char Type, int Offset, int Length, int Decimals);

/// <summary>
/// Reads Visual FoxPro and dBase tables (.dbf, with memo text from the .fpt or .dbt next to it), the files
/// Visual EstiTrack keeps its data in. Read-only: the files are opened for reading only, and shared so
/// EstiTrack and everyone using it keep working while Foreman reads.
/// </summary>
public sealed class FoxProTable
{
    static FoxProTable() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public string Path { get; }
    public string Name => System.IO.Path.GetFileNameWithoutExtension(Path);
    public IReadOnlyList<FoxField> Fields { get; }
    public int RecordCount { get; }
    public DateTime LastWrite { get; }

    private readonly int _headerLength, _recordLength;
    private readonly bool _vfp;
    private readonly Encoding _text;

    private FoxProTable(string path, List<FoxField> fields, int count, int headerLength, int recordLength, bool vfp, Encoding text, DateTime lastWrite)
    {
        Path = path; Fields = fields; RecordCount = count; _headerLength = headerLength; _recordLength = recordLength; _vfp = vfp; _text = text; LastWrite = lastWrite;
    }

    internal static FileStream OpenShared(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);

    /// <summary>Reads the table's layout (its columns and how many records it has) without reading the records.</summary>
    public static FoxProTable Open(string path)
    {
        using var fs = OpenShared(path);
        var head = new byte[32];
        ReadExactly(fs, head, 32, path);
        var version = head[0];
        var count = BitConverter.ToInt32(head, 4);
        var headerLength = BitConverter.ToUInt16(head, 8);
        var recordLength = BitConverter.ToUInt16(head, 10);
        if (headerLength < 33 || recordLength < 1 || count < 0) throw new InvalidDataException($"{System.IO.Path.GetFileName(path)} isn't a FoxPro table.");
        var vfp = version is 0x30 or 0x31 or 0x32;
        var text = CodePage(head[29]);

        var fields = new List<FoxField>();
        var buf = new byte[32];
        var offset = 1; // byte 0 of a record is the deleted flag
        while (fs.Position + 32 <= headerLength)
        {
            if (fs.Read(buf, 0, 1) != 1 || buf[0] == 0x0D) break;
            ReadExactly(fs, buf, 31, path, 1);
            var name = Encoding.ASCII.GetString(buf, 0, 11).Split('\0')[0].Trim();
            var type = char.ToUpperInvariant((char)buf[11]);
            int length = buf[16], decimals = buf[17];
            if (type == 'C' && !vfp) length |= decimals << 8; // old dBase/Clipper long character fields
            // VFP stores each field's place in the record; older formats don't, so count it up.
            var at = vfp && BitConverter.ToInt32(buf, 12) > 0 ? BitConverter.ToInt32(buf, 12) : offset;
            if (type != '0') fields.Add(new FoxField(name, type, at, length, type == 'C' ? 0 : decimals)); // '0' is VFP's hidden _NullFlags
            offset += length;
        }
        // Some tools write a short record count; the file size is the truth.
        var fromSize = (int)Math.Max(0, (fs.Length - headerLength) / recordLength);
        if (count > fromSize) count = fromSize;
        return new FoxProTable(path, fields, count, headerLength, recordLength, vfp, text, File.GetLastWriteTime(path));
    }

    /// <summary>Every record that isn't marked deleted, as column name → value. Values are strings, numbers, dates, bools or null.</summary>
    public IEnumerable<FoxRecord> Read(Func<FoxRecord, bool>? where = null)
    {
        using var fs = OpenShared(Path);
        using var memo = Memo.Open(Path, _vfp);
        fs.Position = _headerLength;
        var rec = new byte[_recordLength];
        for (var i = 0; i < RecordCount; i++)
        {
            var got = 0;
            while (got < _recordLength) { var r = fs.Read(rec, got, _recordLength - got); if (r <= 0) break; got += r; }
            if (got < _recordLength) yield break; // a record EstiTrack is still adding
            if (rec[0] == (byte)'*') continue;
            var values = new Dictionary<string, object?>(Fields.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var f in Fields)
            {
                if (f.Offset + f.Length > _recordLength) continue;
                values[f.Name] = Value(f, rec.AsSpan(f.Offset, f.Length), memo);
            }
            var item = new FoxRecord(i + 1, values);
            if (where is null || where(item)) yield return item;
        }
    }

    private object? Value(FoxField f, ReadOnlySpan<byte> b, Memo? memo)
    {
        switch (f.Type)
        {
            case 'C':
            case 'V':
            {
                var s = _text.GetString(b).TrimEnd('\0', ' ');
                return s;
            }
            case 'N':
            case 'F':
            {
                var s = Encoding.ASCII.GetString(b).Trim('\0', ' ');
                if (s.Length == 0 || s.StartsWith('*')) return null;
                return decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;
            }
            case 'I':
                return b.Length >= 4 ? BitConverter.ToInt32(b) : null;
            case 'Y':
                return b.Length >= 8 ? BitConverter.ToInt64(b) / 10000m : null;
            case 'B':
                return b.Length >= 8 ? Math.Round((decimal)BitConverter.ToDouble(b), Math.Max(f.Decimals, 4)) : null;
            case 'L':
                return b.Length > 0 && b[0] is (byte)'T' or (byte)'t' or (byte)'Y' or (byte)'y' ? true
                     : b.Length > 0 && b[0] is (byte)'F' or (byte)'f' or (byte)'N' or (byte)'n' ? false : null;
            case 'D':
            {
                var s = Encoding.ASCII.GetString(b).Trim('\0', ' ');
                return DateTime.TryParseExact(s, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
            }
            case 'T':
            {
                if (b.Length < 8) return null;
                var julian = BitConverter.ToInt32(b);
                var ms = BitConverter.ToInt32(b[4..]);
                if (julian <= 0) return null;
                // Julian day 2440588 is 1 Jan 1970.
                try { return new DateTime(1970, 1, 1).AddDays(julian - 2440588).AddMilliseconds(ms); }
                catch (ArgumentOutOfRangeException) { return null; }
            }
            case 'M':
            case 'G':
            case 'W':
            {
                if (memo is null || f.Type != 'M') return null;
                long block = b.Length == 4 ? BitConverter.ToInt32(b)
                    : long.TryParse(Encoding.ASCII.GetString(b).Trim('\0', ' '), out var n) ? n : 0;
                return block > 0 ? memo.Text(block, _text) : "";
            }
            default:
                return null; // pictures, OLE objects and the like aren't shown
        }
    }

    private static Encoding CodePage(byte mark)
    {
        var cp = mark switch
        {
            0x01 => 437, 0x02 => 850, 0x03 => 1252, 0x64 => 852, 0x65 => 866, 0x7D => 1255, 0x7E => 1256,
            0xC8 => 1250, 0xC9 => 1251, 0xCA => 1254, 0xCB => 1253, _ => 1252,
        };
        try { return Encoding.GetEncoding(cp); } catch { return Encoding.Latin1; }
    }

    private static void ReadExactly(Stream s, byte[] buf, int count, string path, int start = 0)
    {
        var got = 0;
        while (got < count) { var n = s.Read(buf, start + got, count - got); if (n <= 0) throw new InvalidDataException($"{System.IO.Path.GetFileName(path)} is cut short."); got += n; }
    }

    /// <summary>The memo file (.fpt for FoxPro, .dbt for dBase) that holds long text.</summary>
    private sealed class Memo : IDisposable
    {
        private readonly FileStream _fs;
        private readonly int _blockSize;
        private readonly bool _fox;

        private Memo(FileStream fs, int blockSize, bool fox) { _fs = fs; _blockSize = blockSize; _fox = fox; }

        public static Memo? Open(string dbf, bool vfp)
        {
            foreach (var ext in new[] { ".fpt", ".FPT", ".dbt", ".DBT" })
            {
                var p = System.IO.Path.ChangeExtension(dbf, ext);
                if (!File.Exists(p)) continue;
                try
                {
                    var fs = OpenShared(p);
                    var head = new byte[8];
                    if (fs.Read(head, 0, 8) < 8) { fs.Dispose(); return null; }
                    var fox = ext.Equals(".fpt", StringComparison.OrdinalIgnoreCase);
                    var size = fox ? (head[6] << 8) | head[7] : 512;
                    return new Memo(fs, size > 0 ? size : 64, fox);
                }
                catch (IOException) { return null; }
            }
            return null;
        }

        public string Text(long block, Encoding enc)
        {
            try
            {
                _fs.Position = block * _blockSize;
                if (_fox)
                {
                    var head = new byte[8];
                    if (_fs.Read(head, 0, 8) < 8) return "";
                    var len = (head[4] << 24) | (head[5] << 16) | (head[6] << 8) | head[7];
                    if (len <= 0 || len > 4_000_000) return "";
                    var data = new byte[len];
                    var got = 0; while (got < len) { var n = _fs.Read(data, got, len - got); if (n <= 0) break; got += n; }
                    return enc.GetString(data, 0, got).TrimEnd('\0', ' ');
                }
                // dBase III: text ends at 0x1A 0x1A.
                var sb = new List<byte>();
                var buf = new byte[512];
                while (sb.Count < 4_000_000)
                {
                    var n = _fs.Read(buf, 0, buf.Length); if (n <= 0) break;
                    var end = Array.IndexOf(buf, (byte)0x1A, 0, n);
                    sb.AddRange(buf.AsSpan(0, end >= 0 ? end : n).ToArray());
                    if (end >= 0) break;
                }
                return enc.GetString(sb.ToArray()).TrimEnd('\0', ' ');
            }
            catch (IOException) { return ""; }
        }

        public void Dispose() => _fs.Dispose();
    }
}

/// <summary>One record of a FoxPro table: its record number (1 = first) and its values by column name.</summary>
public sealed record FoxRecord(int Number, IReadOnlyDictionary<string, object?> Values)
{
    public object? this[string field] => Values.TryGetValue(field, out var v) ? v : null;

    public string Text(string? field) => field is null ? "" : Show(this[field]);

    /// <summary>A value as the shop would write it: dates as 12/17/2026, numbers without trailing zeros.</summary>
    public static string Show(object? v) => v switch
    {
        null => "",
        DateTime d when d.TimeOfDay == TimeSpan.Zero => d.ToString("MM/dd/yyyy", CultureInfo.InvariantCulture),
        DateTime d => d.ToString("MM/dd/yyyy h:mm tt", CultureInfo.InvariantCulture),
        // Money and prices (2 or more decimals in EstiTrack) keep their cents; counts and job numbers show plain.
        decimal m => m.ToString(m.Scale >= 2 ? "0.00##" : "0.####", CultureInfo.InvariantCulture),
        bool b => b ? "Yes" : "No",
        _ => v.ToString()?.Trim() ?? "",
    };
}
