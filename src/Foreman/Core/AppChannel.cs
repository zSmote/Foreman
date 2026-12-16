using System.Reflection;

namespace Foreman.Core;

/// <summary>
/// Which kind of Foreman this is. The everyday build ("stable") is what the shop runs. A "test" build is
/// a separate program, Foreman-Test.exe, for trying the next version: it keeps its own settings and
/// pictures (in a "Foreman Test" folder), can run next to the everyday Foreman, and only ever updates to
/// other test builds. The everyday Foreman never installs a test build.
/// </summary>
public static class AppChannel
{
    /// <summary>Set when the program is built, with -p:ForemanChannel=test.</summary>
    public static bool IsTest { get; } = string.Equals(
        typeof(AppChannel).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "ForemanChannel")?.Value, "test", StringComparison.OrdinalIgnoreCase);

    /// <summary>"Foreman" or "Foreman Test": the window title and the name of its folders.</summary>
    public static string Name => IsTest ? "Foreman Test" : "Foreman";

    /// <summary>The file a release carries for this kind of Foreman.</summary>
    public static string AssetName => IsTest ? "Foreman-Test.exe" : "Foreman.zip";
}
