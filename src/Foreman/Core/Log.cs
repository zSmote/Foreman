namespace Foreman.Core;

/// <summary>
/// A simple activity and error log, kept in %APPDATA%\Foreman\foreman.log and shown on the Configuration tab.
/// </summary>
public static class Log
{
    private static readonly object Gate = new();
    private const long MaxBytes = 1_000_000;

    public static string FilePath => Path.Combine(SettingsStore.DefaultFolder, "foreman.log");

    public static event Action? Changed;

    public static void Info(string message) => Write("INFO ", message);
    public static void Warn(string message) => Write("WARN ", message);

    public static void Error(string message, Exception? ex = null) =>
        Write("ERROR", ex is null ? message : $"{message}: {Describe(ex)}");

    /// <summary>The exception and all its inner exceptions on one line, which is what tells you why a download failed.</summary>
    public static string Describe(Exception ex)
    {
        var parts = new List<string>();
        for (var e = ex; e is not null; e = e.InnerException) parts.Add($"{e.GetType().Name}: {e.Message}");
        return string.Join(" -> ", parts);
    }

    private static void Write(string level, string message)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(SettingsStore.DefaultFolder);
                var info = new FileInfo(FilePath);
                if (info.Exists && info.Length > MaxBytes)
                    File.Move(FilePath, FilePath + ".old", overwrite: true);
                File.AppendAllText(FilePath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {level}  {message.Replace('\n', ' ')}{Environment.NewLine}");
            }
            Changed?.Invoke();
        }
        catch
        {
            // Logging must never crash the app.
        }
    }

    public static List<string> Tail(int lines = 300)
    {
        try
        {
            lock (Gate)
            {
                if (!File.Exists(FilePath)) return new();
                var all = File.ReadAllLines(FilePath);
                return all.Skip(Math.Max(0, all.Length - lines)).Reverse().ToList();
            }
        }
        catch { return new(); }
    }

    public static void Clear()
    {
        lock (Gate) { try { File.WriteAllText(FilePath, ""); } catch { } }
        Changed?.Invoke();
    }
}
