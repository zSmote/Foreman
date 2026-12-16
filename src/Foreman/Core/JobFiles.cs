namespace Foreman.Core;

public sealed record JobFile(string Name, string Where, bool IsFolder, string Path, DateTime Modified);

/// <summary>Finds files and folders in the job folder whose names contain a job number. Read-only.</summary>
public static class JobFiles
{
    private const int MaxDepth = 3;       // Jobs\2026\24-1187\file.pdf
    private const int MaxResults = 60;
    private static readonly TimeSpan TimeLimit = TimeSpan.FromSeconds(8);

    public static List<JobFile> Find(string root, string query)
    {
        var results = new List<JobFile>();
        query = query.Trim();
        if (string.IsNullOrWhiteSpace(root) || query.Length == 0) return results;
        root = root.Trim();
        if (!Directory.Exists(root))
            throw new DirectoryNotFoundException($"Can't reach the job folder: {root}");

        var started = DateTime.UtcNow;
        var rootParent = System.IO.Path.GetFileName(root.TrimEnd('\\', '/'));
        var pending = new Queue<(string dir, int depth)>();
        pending.Enqueue((root, 0));

        while (pending.Count > 0 && results.Count < MaxResults && DateTime.UtcNow - started < TimeLimit)
        {
            var (dir, depth) = pending.Dequeue();
            IEnumerable<FileSystemInfo> entries;
            try { entries = new DirectoryInfo(dir).EnumerateFileSystemInfos().ToList(); }
            catch (UnauthorizedAccessException) { continue; }
            catch (IOException) { continue; }

            foreach (var e in entries.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
            {
                if (e.Name.StartsWith("~$") || e.Attributes.HasFlag(FileAttributes.Hidden)) continue;
                var isDir = e is DirectoryInfo;
                if (e.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
                {
                    var rel = System.IO.Path.GetRelativePath(root, System.IO.Path.GetDirectoryName(e.FullName)!);
                    var where = rel == "." ? rootParent : System.IO.Path.Combine(rootParent, rel);
                    results.Add(new JobFile(e.Name, where, isDir, e.FullName, e.LastWriteTime));
                    if (results.Count >= MaxResults) break;
                }
                // Look inside folders too, so files in a job's folder show up.
                if (isDir && depth + 1 < MaxDepth) pending.Enqueue((e.FullName, depth + 1));
            }
        }

        // Folders first, then newest files.
        return results.OrderByDescending(r => r.IsFolder).ThenByDescending(r => r.Modified).ToList();
    }

    public sealed record Entry(string Name, bool IsFolder, string Path, DateTime Modified, long Size);

    /// <summary>The folders and files in one folder of the job folder, folders first. <paramref name="path"/> blank means the top.</summary>
    public static (string Folder, List<Entry> Entries, bool Truncated) List(string root, string? path)
    {
        root = System.IO.Path.GetFullPath(root.Trim());
        var folder = string.IsNullOrWhiteSpace(path) ? root : System.IO.Path.GetFullPath(path);
        if (!SameOrInside(root, folder)) folder = root;
        if (!Directory.Exists(folder)) throw new DirectoryNotFoundException($"Can't reach {folder}");
        var list = new List<Entry>();
        foreach (var e in new DirectoryInfo(folder).EnumerateFileSystemInfos())
        {
            if (e.Name.StartsWith("~$") || e.Attributes.HasFlag(FileAttributes.Hidden) || e.Attributes.HasFlag(FileAttributes.System)) continue;
            list.Add(new Entry(e.Name, e is DirectoryInfo, e.FullName, e.LastWriteTime, e is FileInfo f ? f.Length : 0));
            if (list.Count >= 3000) break;
        }
        list = list.OrderByDescending(e => e.IsFolder).ThenBy(e => e.Name, NaturalOrder.Instance).ToList();
        return (folder, list, list.Count >= 3000);
    }

    /// <summary>Renames a file or folder in place. Only the name changes; it stays in the same folder.</summary>
    public static string Rename(string root, string path, string newName)
    {
        newName = newName.Trim();
        if (!IsInside(root, path)) throw new UnauthorizedAccessException("Only files in the prints and layouts folder can be renamed.");
        if (newName.Length == 0 || newName.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0 || newName is "." or "..")
            throw new ArgumentException("That name has characters Windows doesn't allow ( \\ / : * ? \" < > | ).");
        var target = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(path)!, newName);
        if (string.Equals(target, path, StringComparison.Ordinal)) return path;
        bool caseOnly = string.Equals(target, path, StringComparison.OrdinalIgnoreCase);
        if (!caseOnly && (File.Exists(target) || Directory.Exists(target))) throw new IOException($"There's already something named \"{newName}\" in that folder.");
        if (Directory.Exists(path))
        {
            if (caseOnly) { var tmp = path + ".rename-" + Guid.NewGuid().ToString("N")[..6]; Directory.Move(path, tmp); Directory.Move(tmp, target); }
            else Directory.Move(path, target);
        }
        else File.Move(path, target);
        return target;
    }

    /// <summary>Deletes a file or folder. On this PC's drives it goes to the Recycle Bin; network shares have none, so it's gone.</summary>
    public static void Delete(string root, string path)
    {
        if (!IsInside(root, path)) throw new UnauthorizedAccessException("Only files in the prints and layouts folder can be deleted.");
        var recycle = Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin;
        var ui = Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs;
        if (Directory.Exists(path)) Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(path, ui, recycle);
        else Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(path, ui, recycle);
    }

    public static bool IsNetwork(string path)
    {
        try { return path.StartsWith(@"\\") || new DriveInfo(System.IO.Path.GetPathRoot(System.IO.Path.GetFullPath(path))!).DriveType == DriveType.Network; }
        catch { return true; }
    }

    private static bool SameOrInside(string root, string path) =>
        string.Equals(System.IO.Path.GetFullPath(path).TrimEnd('\\', '/'), System.IO.Path.GetFullPath(root).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase) || IsInside(root, path);

    /// <summary>Sorts "24-2" before "24-10", like Windows Explorer.</summary>
    private sealed class NaturalOrder : IComparer<string>
    {
        public static readonly NaturalOrder Instance = new();
        public int Compare(string? a, string? b)
        {
            a ??= ""; b ??= "";
            int i = 0, j = 0;
            while (i < a.Length && j < b.Length)
            {
                if (char.IsDigit(a[i]) && char.IsDigit(b[j]))
                {
                    int si = i, sj = j;
                    while (i < a.Length && char.IsDigit(a[i])) i++;
                    while (j < b.Length && char.IsDigit(b[j])) j++;
                    var na = a[si..i].TrimStart('0'); var nb = b[sj..j].TrimStart('0');
                    if (na.Length != nb.Length) return na.Length.CompareTo(nb.Length);
                    var c = string.CompareOrdinal(na, nb); if (c != 0) return c;
                }
                else
                {
                    var c = char.ToUpperInvariant(a[i]).CompareTo(char.ToUpperInvariant(b[j])); if (c != 0) return c;
                    i++; j++;
                }
            }
            return (a.Length - i).CompareTo(b.Length - j);
        }
    }

    public static bool IsInside(string root, string path)
    {
        if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(path)) return false;
        var full = System.IO.Path.GetFullPath(path);
        var baseDir = System.IO.Path.GetFullPath(root.Trim()).TrimEnd('\\', '/') + System.IO.Path.DirectorySeparatorChar;
        return full.StartsWith(baseDir, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Makes a new folder inside the prints and layouts folder. Returns its path.</summary>
    public static string CreateFolder(string root, string parent, string name)
    {
        name = (name ?? "").Trim().TrimEnd('.');
        if (name.Length == 0) throw new InvalidOperationException("Type a name for the folder.");
        if (name.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0) throw new InvalidOperationException("A folder name can't contain \\ / : * ? \" < > |");
        if (!SameOrInside(root, parent) || !Directory.Exists(parent)) throw new InvalidOperationException("New folders can only go inside the prints and layouts folder.");
        var path = System.IO.Path.Combine(parent, name);
        if (Directory.Exists(path) || File.Exists(path)) throw new InvalidOperationException($"There's already something called {name} there.");
        Directory.CreateDirectory(path);
        return path;
    }
}
