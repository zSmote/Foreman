using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Foreman.Core;

/// <summary>This copy of Foreman's version, e.g. "1.0.0-beta.1".</summary>
public static class AppVersion
{
    public static string Current { get; } =
        (typeof(AppVersion).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0")
        .Split('+')[0];

    /// <summary>"1.0 beta 1" style, for people.</summary>
    public static string Display => Friendly(Current);

    public static string Friendly(string v)
    {
        v = v.TrimStart('v', 'V');
        var dash = v.IndexOf('-');
        var core = dash < 0 ? v : v[..dash];
        if (core.EndsWith(".0") && core.Count(c => c == '.') == 2) core = core[..^2];
        if (dash < 0) return core;
        var pre = v[(dash + 1)..].Replace('.', ' ');
        return $"{core} {pre}";
    }

    /// <summary>Compares versions like 1.0.0, 1.0.0-beta.2 and v1.1.0. A release beats its own betas.</summary>
    public static int Compare(string a, string b)
    {
        static (int[] nums, string[] pre) Parse(string v)
        {
            v = v.Trim().TrimStart('v', 'V').Split('+')[0];
            var dash = v.IndexOf('-');
            var core = dash < 0 ? v : v[..dash];
            var nums = core.Split('.').Select(p => int.TryParse(p, out var n) ? n : 0).ToArray();
            var pre = dash < 0 ? Array.Empty<string>() : v[(dash + 1)..].Split('.');
            return (nums, pre);
        }
        var (an, ap) = Parse(a);
        var (bn, bp) = Parse(b);
        for (int i = 0; i < Math.Max(an.Length, bn.Length); i++)
        {
            int x = i < an.Length ? an[i] : 0, y = i < bn.Length ? bn[i] : 0;
            if (x != y) return x.CompareTo(y);
        }
        if (ap.Length == 0 || bp.Length == 0) return bp.Length.CompareTo(ap.Length); // no "-beta" is newer
        for (int i = 0; i < Math.Min(ap.Length, bp.Length); i++)
        {
            var bothNumbers = int.TryParse(ap[i], out var x) & int.TryParse(bp[i], out var y);
            var c = bothNumbers ? x.CompareTo(y) : string.Compare(ap[i], bp[i], StringComparison.OrdinalIgnoreCase);
            if (c != 0) return c;
        }
        return ap.Length.CompareTo(bp.Length);
    }
}

/// <summary>
/// Looks for a newer Foreman on GitHub (the zSmote/Foreman releases) and installs it.
/// The everyday Foreman only takes releases that carry Foreman.zip, and skips pre-releases unless it is a beta
/// itself. The test build only takes pre-releases that carry Foreman-Test.exe. So the two never cross over.
/// The repository is private, so an optional read-only token can be saved on this PC; it's kept encrypted
/// for this Windows user and is only ever sent to api.github.com.
/// </summary>
public sealed class Updater
{
    public const string Repo = "zSmote/Foreman";
    public static string AssetName => AppChannel.AssetName;

    public sealed record Release(string Tag, string Version, string Name, string Notes, string PublishedAt, bool Prerelease, long AssetId, long AssetSize, string PageUrl);

    public sealed record CheckResult(bool Ok, bool Newer, Release? Latest, string Message, bool NeedsToken = false);

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        c.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Foreman-Updater", AppVersion.Current.Replace('+', '.')));
        c.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
        return c;
    }

    private static string TokenPath => Path.Combine(SettingsStore.DefaultFolder, "update-token.dat");

    public static bool HasToken => File.Exists(TokenPath);

    public static void SaveToken(string token)
    {
        token = token.Trim();
        if (token.Length == 0) { try { File.Delete(TokenPath); } catch { } return; }
        Directory.CreateDirectory(SettingsStore.DefaultFolder);
        var sealedBytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(token), null, DataProtectionScope.CurrentUser);
        File.WriteAllBytes(TokenPath, sealedBytes);
    }

    private static string? LoadToken()
    {
        try
        {
            if (!File.Exists(TokenPath)) return null;
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(TokenPath), null, DataProtectionScope.CurrentUser));
        }
        catch { return null; }
    }

    private static HttpRequestMessage Request(string url, string accept)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Accept.ParseAdd(accept);
        if (LoadToken() is { Length: > 0 } token) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return req;
    }

    public async Task<CheckResult> CheckAsync()
    {
        try
        {
            // The list (not /latest) so beta and test releases count too.
            using var res = await Http.SendAsync(Request($"https://api.github.com/repos/{Repo}/releases?per_page=100", "application/vnd.github+json"));
            if (res.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Unauthorized)
                return new(false, false, null, HasToken
                    ? "GitHub didn't accept the saved token. It may have expired. Paste a new one below."
                    : "GitHub didn't show Foreman's releases. If the repository is still private, paste a read-only token below.", NeedsToken: true);
            if ((int)res.StatusCode == 403)
                return new(false, false, null, "GitHub is limiting requests right now. Foreman will try again later.");
            res.EnsureSuccessStatusCode();

            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            Release? best = null;
            var acceptBetas = AppChannel.IsTest || AppVersion.Current.Contains('-');
            foreach (var r in doc.RootElement.EnumerateArray())
            {
                if (r.GetProperty("draft").GetBoolean()) continue;
                var prerelease = r.GetProperty("prerelease").GetBoolean();
                if (prerelease && !acceptBetas) continue; // a shop PC on a finished version never takes a beta or test build
                if (AppChannel.IsTest && !prerelease) continue;
                var tag = r.GetProperty("tag_name").GetString() ?? "";
                long assetId = 0, size = 0;
                foreach (var a in r.GetProperty("assets").EnumerateArray())
                {
                    var n = a.GetProperty("name").GetString() ?? "";
                    if (n.Equals(AssetName, StringComparison.OrdinalIgnoreCase))
                    { assetId = a.GetProperty("id").GetInt64(); size = a.GetProperty("size").GetInt64(); }
                }
                if (assetId == 0) continue; // a release for the other kind of Foreman
                var rel = new Release(tag, tag.TrimStart('v', 'V'), r.GetProperty("name").GetString() ?? tag,
                    r.TryGetProperty("body", out var body) ? body.GetString() ?? "" : "",
                    r.TryGetProperty("published_at", out var pub) && pub.ValueKind == JsonValueKind.String ? DateTime.Parse(pub.GetString()!).ToLocalTime().ToString("MMM d, yyyy") : "",
                    prerelease, assetId, size, r.GetProperty("html_url").GetString() ?? "");
                if (best is null || AppVersion.Compare(rel.Version, best.Version) > 0) best = rel;
            }
            if (best is null) return new(true, false, null, "No releases on GitHub yet.");
            var newer = AppVersion.Compare(best.Version, AppVersion.Current) > 0;
            return new(true, newer, best, newer ? $"Version {AppVersion.Friendly(best.Version)} is ready to install." : "You have the latest version.");
        }
        catch (HttpRequestException ex)
        {
            return new(false, false, null, "Couldn't reach GitHub. Check the internet connection. (" + ex.Message + ")");
        }
        catch (TaskCanceledException)
        {
            return new(false, false, null, "GitHub took too long to answer. Try again in a bit.");
        }
    }

    /// <summary>
    /// Downloads the release (Foreman.zip, or Foreman-Test.exe for the test build), puts the new program
    /// (and the Data folder) next to the running one,
    /// and starts it. Windows lets a running program's file be renamed, so the old one is moved aside
    /// and cleaned up the next time Foreman starts.
    /// </summary>
    public async Task InstallAsync(Release release, IProgress<int> progress)
    {
        var exe = Environment.ProcessPath ?? Application.ExecutablePath;
        var dir = Path.GetDirectoryName(exe)!;
        var work = Path.Combine(Path.GetTempPath(), "Foreman-update-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(work);
        var zipPath = Path.Combine(work, AssetName);

        using (var res = await Http.SendAsync(Request($"https://api.github.com/repos/{Repo}/releases/assets/{release.AssetId}", "application/octet-stream"), HttpCompletionOption.ResponseHeadersRead))
        {
            res.EnsureSuccessStatusCode();
            var total = res.Content.Headers.ContentLength ?? release.AssetSize;
            await using var src = await res.Content.ReadAsStreamAsync();
            await using var dst = File.Create(zipPath);
            var buf = new byte[81920];
            long done = 0; int read, last = -1;
            while ((read = await src.ReadAsync(buf)) > 0)
            {
                await dst.WriteAsync(buf.AsMemory(0, read));
                done += read;
                var pct = total > 0 ? (int)(done * 100 / total) : 0;
                if (pct != last) { progress.Report(pct); last = pct; }
            }
        }

        string newExe, root;
        if (zipPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            newExe = zipPath; // the test build is the program itself; the catalog is built into it
            root = work;
        }
        else
        {
            var unpacked = Path.Combine(work, "files");
            ZipFile.ExtractToDirectory(zipPath, unpacked);
            newExe = Directory.GetFiles(unpacked, "Foreman.exe", SearchOption.AllDirectories).FirstOrDefault()
                ?? throw new InvalidOperationException("The download doesn't contain Foreman.exe.");
            root = Path.GetDirectoryName(newExe)!;
        }

        var old = exe + ".old";
        try { File.Delete(old); } catch { }
        File.Move(exe, old);
        try { File.Copy(newExe, exe); }
        catch { File.Move(old, exe); throw; } // put the working copy back if the new one can't go in

        // Everything else in the zip (README, Data\*.csv) replaces what's there.
        foreach (var f in Directory.GetFiles(root, "*", SearchOption.AllDirectories))
        {
            if (string.Equals(f, newExe, StringComparison.OrdinalIgnoreCase)) continue;
            var target = Path.Combine(dir, Path.GetRelativePath(root, f));
            try { Directory.CreateDirectory(Path.GetDirectoryName(target)!); File.Copy(f, target, overwrite: true); }
            catch (Exception ex) { Log.Error($"Update: couldn't copy {Path.GetFileName(f)}", ex); }
        }
        try { Directory.Delete(work, true); } catch { }
        Log.Info($"Updated from {AppVersion.Current} to {release.Version}");
        Process.Start(new ProcessStartInfo(exe, "--after-update") { UseShellExecute = true, WorkingDirectory = dir });
    }

    /// <summary>Removes the old program file left behind by an update.</summary>
    public static void CleanUpAfterUpdate()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (exe is null) return;
            var old = exe + ".old";
            for (int i = 0; i < 10 && File.Exists(old); i++)
            {
                try { File.Delete(old); } catch { Thread.Sleep(300); } // the old copy may still be closing
            }
        }
        catch { }
    }
}
