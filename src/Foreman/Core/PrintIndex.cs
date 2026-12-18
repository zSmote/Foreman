using System.Text;
using System.Text.Json;
using DocumentFormat.OpenXml.Packaging;
using UglyToad.PdfPig;

namespace Foreman.Core;

/// <summary>
/// The words inside every print and layout in the prints and layouts folder, so a tap or drill size can be searched
/// across all of them. Read once in the background and kept in %APPDATA%\Foreman\print-text.json; after that only new
/// or changed files are read again. Foreman only reads the files, it never changes them.
/// </summary>
public sealed class PrintIndex
{
    public sealed class Entry
    {
        public string Path { get; set; } = "";
        public long Size { get; set; }
        public long Ticks { get; set; }
        /// <summary>The file's words, normalized for matching (see <see cref="SizeSearch.Normalize"/>).</summary>
        public string Text { get; set; } = "";
        /// <summary>text (words in the file), scan (read with Windows' text reader), none (nothing readable), error.</summary>
        public string How { get; set; } = "";
    }

    public sealed record Hit(string Name, string Where, string Path, DateTime Modified, string Snippet, int At, int Length, int Count, string How);

    public sealed record Status(bool Running, int Done, int Total, int Files, int Scanned, int Unreadable, string? Error);

    private static readonly string[] Extensions = { ".pdf", ".docx", ".jpg", ".jpeg", ".png", ".tif", ".tiff", ".bmp" };
    private const int MaxDepth = 6;            // Jobs\2026\24-1187\Prints\Old\file.pdf
    private const long MaxBytes = 80_000_000;  // bigger than any print; skips stray videos and archives
    private const int MaxPdfPages = 12;
    private const int MaxHits = 300;
    private static string CachePath => System.IO.Path.Combine(SettingsStore.DefaultFolder, "print-text.json");

    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lock = new();
    private Task? _running;
    private DateTime _lastRefresh = DateTime.MinValue;
    private string _lastRoot = "";
    private int _done, _total;
    private string? _error;
    private bool _dirty;

    /// <summary>Reads the words off a scanned PDF or picture (Windows' text reader). Given by the window, since it needs Windows.</summary>
    public Func<string, byte[], CancellationToken, Task<string>>? ReadScan { get; set; }

    public PrintIndex() => Load();

    public Status Now()
    {
        lock (_lock)
        {
            var root = _lastRoot;
            var inside = _entries.Values.Where(e => JobFiles.IsInside(root, e.Path)).ToList();
            return new Status(_running is { IsCompleted: false }, _done, _total, inside.Count,
                inside.Count(e => e.How == "scan"), inside.Count(e => e.How is "none" or "error"), _error);
        }
    }

    /// <summary>Starts reading new and changed files in the background, unless that's already going or was done a moment ago.</summary>
    public void Refresh(string root, bool soon = false)
    {
        if (string.IsNullOrWhiteSpace(root)) return;
        root = root.Trim();
        lock (_lock)
        {
            if (_running is { IsCompleted: false }) return;
            var sameRoot = string.Equals(root, _lastRoot, StringComparison.OrdinalIgnoreCase);
            if (sameRoot && DateTime.UtcNow - _lastRefresh < (soon ? TimeSpan.FromMinutes(2) : TimeSpan.FromMinutes(15))) return;
            _lastRoot = root;
            _lastRefresh = DateTime.UtcNow;
            _running = Task.Run(() => RefreshAsync(root));
        }
    }

    private async Task RefreshAsync(string root)
    {
        var started = DateTime.UtcNow;
        try
        {
            _error = null;
            if (!Directory.Exists(root)) { _error = $"Can't reach {root}"; return; }
            var files = Walk(root);
            List<FileInfo> todo;
            lock (_lock)
            {
                todo = files.Where(f => !_entries.TryGetValue(f.FullName, out var e) || e.Size != f.Length || e.Ticks != f.LastWriteTimeUtc.Ticks)
                            .OrderByDescending(f => f.LastWriteTimeUtc) // newest jobs first, they're the likeliest to be searched for
                            .ToList();
                // Files that were deleted or moved out of the folder.
                var present = new HashSet<string>(files.Select(f => f.FullName), StringComparer.OrdinalIgnoreCase);
                foreach (var gone in _entries.Keys.Where(k => JobFiles.IsInside(root, k) && !present.Contains(k)).ToList()) { _entries.Remove(gone); _dirty = true; }
                _total = todo.Count; _done = 0;
            }
            Log.Info($"Prints search: {files.Count} prints and layouts in {root}, {todo.Count} new or changed to read");
            var lastSave = DateTime.UtcNow;
            foreach (var f in todo)
            {
                var entry = await ReadAsync(f);
                lock (_lock) { _entries[f.FullName] = entry; _done++; _dirty = true; }
                if (DateTime.UtcNow - lastSave > TimeSpan.FromSeconds(30)) { Save(); lastSave = DateTime.UtcNow; }
            }
            Save();
            if (todo.Count > 0) Log.Info($"Prints search: read {todo.Count} files in {(DateTime.UtcNow - started).TotalSeconds:0}s");
        }
        catch (Exception ex)
        {
            _error = ex.Message;
            Log.Error("Prints search: couldn't read the prints and layouts folder", ex);
        }
        finally { lock (_lock) _lastRefresh = DateTime.UtcNow; }
    }

    private static List<FileInfo> Walk(string root)
    {
        var list = new List<FileInfo>();
        var pending = new Queue<(DirectoryInfo dir, int depth)>();
        pending.Enqueue((new DirectoryInfo(root), 0));
        while (pending.Count > 0)
        {
            var (dir, depth) = pending.Dequeue();
            IEnumerable<FileSystemInfo> entries;
            try { entries = dir.EnumerateFileSystemInfos().ToList(); }
            catch (UnauthorizedAccessException) { continue; }
            catch (IOException) { continue; }
            foreach (var e in entries)
            {
                if (e.Name.StartsWith("~$") || e.Attributes.HasFlag(FileAttributes.Hidden) || e.Attributes.HasFlag(FileAttributes.System)) continue;
                if (e is DirectoryInfo d) { if (depth + 1 < MaxDepth) pending.Enqueue((d, depth + 1)); continue; }
                if (e is FileInfo f && Extensions.Contains(f.Extension.ToLowerInvariant()) && f.Length > 0 && f.Length <= MaxBytes) list.Add(f);
            }
        }
        return list;
    }

    private async Task<Entry> ReadAsync(FileInfo f)
    {
        var entry = new Entry { Path = f.FullName, Size = f.Length, Ticks = f.LastWriteTimeUtc.Ticks };
        try
        {
            var bytes = ReadShared(f.FullName);
            var ext = f.Extension.ToLowerInvariant();
            string text = "";
            if (ext == ".docx") { text = DocxText(bytes); entry.How = "text"; }
            else if (ext == ".pdf")
            {
                try { text = PdfText(bytes); } catch (Exception ex) { Log.Warn($"Prints search: couldn't read the words in {f.Name}, reading it as a scan: {ex.Message}"); }
                entry.How = "text";
                // A scanned print has no words in it, only a picture of the page.
                if (Letters(text) < 25 && ReadScan is { } scan)
                {
                    var read = await scan(f.FullName, bytes, CancellationToken.None);
                    if (Letters(read) > Letters(text)) { text = read; entry.How = "scan"; }
                }
            }
            else if (ReadScan is { } scan) { text = await scan(f.FullName, bytes, CancellationToken.None); entry.How = "scan"; }
            entry.Text = SizeSearch.Normalize(text);
            if (Letters(entry.Text) == 0) entry.How = "none";
        }
        catch (Exception ex)
        {
            entry.How = "error";
            Log.Warn($"Prints search: couldn't read {f.FullName}: {ex.Message}");
        }
        return entry;
    }

    private static int Letters(string s) { int n = 0; foreach (var c in s) if (char.IsLetterOrDigit(c)) n++; return n; }

    public static string PdfText(byte[] bytes)
    {
        var sb = new StringBuilder();
        using var doc = PdfDocument.Open(bytes);
        int pages = 0;
        foreach (var page in doc.GetPages())
        {
            foreach (var w in page.GetWords()) sb.Append(w.Text).Append(' ');
            sb.Append('\n');
            if (++pages >= MaxPdfPages) break;
        }
        return sb.ToString();
    }

    public static string DocxText(byte[] bytes)
    {
        using var ms = new MemoryStream(bytes);
        using var doc = WordprocessingDocument.Open(ms, false);
        var sb = new StringBuilder();
        void Add(DocumentFormat.OpenXml.OpenXmlElement? root)
        {
            if (root is null) return;
            // Each paragraph (and so each table cell) on its own, so words from side-by-side boxes don't run together.
            foreach (var p in root.Descendants<DocumentFormat.OpenXml.Wordprocessing.Paragraph>()) sb.Append(p.InnerText).Append(" \n");
        }
        Add(doc.MainDocumentPart?.Document?.Body);
        foreach (var h in doc.MainDocumentPart?.HeaderParts ?? Enumerable.Empty<HeaderPart>()) Add(h.Header);
        return sb.ToString();
    }

    private static byte[] ReadShared(string path)
    {
        using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var ms = new MemoryStream();
        f.CopyTo(ms);
        return ms.ToArray();
    }

    /// <summary>Prints and layouts in <paramref name="root"/> that call for the size, newest first.</summary>
    public List<Hit> Search(string root, SizeSearch.Query q)
    {
        List<Entry> snapshot;
        lock (_lock) snapshot = _entries.Values.Where(e => e.Text.Length > 0 && JobFiles.IsInside(root, e.Path)).ToList();
        var top = System.IO.Path.GetFileName(root.Trim().TrimEnd('\\', '/'));
        var hits = new List<Hit>();
        foreach (var e in snapshot)
        {
            var found = SizeSearch.Find(q, e.Text);
            if (found.Count == 0) continue;
            var (snip, at, len) = SizeSearch.Snippet(e.Text, found[0]);
            var rel = System.IO.Path.GetRelativePath(root.Trim(), System.IO.Path.GetDirectoryName(e.Path)!);
            var where = rel == "." ? top : System.IO.Path.Combine(top, rel);
            hits.Add(new Hit(System.IO.Path.GetFileName(e.Path), where, e.Path, new DateTime(e.Ticks, DateTimeKind.Utc).ToLocalTime(), snip, at, len, found.Count, e.How));
        }
        return hits.OrderByDescending(h => h.Modified).Take(MaxHits).ToList();
    }

    // ---------- Kept between runs ----------

    private void Load()
    {
        try
        {
            if (!File.Exists(CachePath)) return;
            using var s = File.OpenRead(CachePath);
            var list = JsonSerializer.Deserialize<List<Entry>>(s) ?? new();
            lock (_lock) foreach (var e in list) _entries[e.Path] = e;
        }
        catch (Exception ex) { Log.Warn($"Prints search: couldn't load {CachePath}, starting over: {ex.Message}"); }
    }

    private void Save()
    {
        List<Entry> list;
        lock (_lock)
        {
            if (!_dirty) return;
            list = _entries.Values.ToList();
            _dirty = false;
        }
        try
        {
            Directory.CreateDirectory(SettingsStore.DefaultFolder);
            var tmp = CachePath + ".tmp";
            using (var s = File.Create(tmp)) JsonSerializer.Serialize(s, list);
            File.Move(tmp, CachePath, overwrite: true);
        }
        catch (Exception ex) { Log.Warn($"Prints search: couldn't save {CachePath}: {ex.Message}"); }
    }
}
