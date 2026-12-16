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

    public static bool IsInside(string root, string path)
    {
        if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(path)) return false;
        var full = System.IO.Path.GetFullPath(path);
        var baseDir = System.IO.Path.GetFullPath(root.Trim()).TrimEnd('\\', '/') + System.IO.Path.DirectorySeparatorChar;
        return full.StartsWith(baseDir, StringComparison.OrdinalIgnoreCase);
    }
}
