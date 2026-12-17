using System.Text.Json;

namespace Foreman.Core;

/// <summary>Everything the user sets on the Configuration tab.</summary>
public sealed class AppSettings
{
    /// <summary>Folder that holds the shared schedule, e.g. \\server\share\Schedule or S:\Schedule.</summary>
    public string ScheduleFolder { get; set; } = "";

    /// <summary>File name of the schedule inside <see cref="ScheduleFolder"/>, e.g. "Shop Schedule.xlsx".</summary>
    public string ScheduleFileName { get; set; } = "";

    /// <summary>Worksheet to show. Blank means the first sheet.</summary>
    public string ScheduleSheet { get; set; } = "";

    /// <summary>Row number (1 = first row) that holds the column headings.</summary>
    public int HeaderRow { get; set; } = 1;

    /// <summary>Column that holds the job number. Blank means detect it from the headings.</summary>
    public string JobColumn { get; set; } = "";

    /// <summary>Column that holds the part number. Blank means detect it from the headings.</summary>
    public string PartColumn { get; set; } = "";

    /// <summary>Reload the schedule every N minutes. 0 turns this off.</summary>
    public int AutoRefreshMinutes { get; set; } = 5;

    /// <summary>The shop's vacation calendar workbook (one sheet per month), e.g. \\server\share\2026 VACATION CALENDAR.xlsx. Blank hides the calendar.</summary>
    public string VacationFile { get; set; } = "";

    /// <summary>Folder Job Prints and Layouts searches for files and folders named with the job number.</summary>
    public string JobFolder { get; set; } = "";

    /// <summary>The shop's blank set-up sheet (.doc or .docx) that new layouts start from.</summary>
    public string LayoutTemplate { get; set; } = "";

    /// <summary>Visual EstiTrack's data folder (its FoxPro .dbf tables), e.g. \\server\EstiTrack\Data. Only ever read.</summary>
    public string EstiTrackFolder { get; set; } = "";

    /// <summary>The EstiTrack tables that hold PO headers and PO lines, by name. Blank means Foreman finds them.</summary>
    public string PoTable { get; set; } = "";
    public string PoLineTable { get; set; } = "";

    /// <summary>Where this app keeps its own data (the parts list). Blank means the default folder.</summary>
    public string DataFolder { get; set; } = "";

    /// <summary>The order of the categories in the sidebar and on Home, by key (parts, schedule, lookup, config).</summary>
    public List<string> NavOrder { get; set; } = new();

    /// <summary>Accent color: "" for the shop's gold (the default), "blue" for blue.</summary>
    public string Theme { get; set; } = "";

    /// <summary>Frosted-glass look for the sidebar, cards and sheets. On unless turned off in Configuration.</summary>
    public bool Glass { get; set; } = true;

    /// <summary>True once the Get Started screen has been finished or skipped, so it isn't shown again.</summary>
    public bool SetupDone { get; set; }

    /// <summary>Schedule zoom, 0.5 to 1.5. 0 means fit the schedule to the window.</summary>
    public double ScheduleZoom { get; set; } = 1;

    /// <summary>Look for a new version on GitHub when Foreman starts and every few hours.</summary>
    public bool AutoUpdate { get; set; } = true;

    /// <summary>Fingerprint of the Davenport catalog last loaded into the parts list, so it's only loaded again when it changes.</summary>
    public string DavenportCatalogHash { get; set; } = "";

    /// <summary>The website tiles on Tooling. Null until someone changes them, so the page shows the starting set.</summary>
    public List<WebSite>? Sites { get; set; }

    /// <summary>New names for the categories, by key (parts, schedule, lookup, tools). Missing keys keep their usual names.</summary>
    public Dictionary<string, string> NavLabels { get; set; } = new();

    /// <summary>Columns hidden in the Charts tables, by table ("tap:Inch threads") and column number.</summary>
    public Dictionary<string, List<int>> ChartHidden { get; set; } = new();

    /// <summary>What Home shows.</summary>
    public HomeOptions Home { get; set; } = new();

    /// <summary>The cycle time calculator: the shop's feed gear chart and its running efficiency.</summary>
    public CycleOptions Cycle { get; set; } = new();

    /// <summary>Copies the values that only Foreman itself sets (not the Configuration form) from another settings object.</summary>
    public void KeepInternal(AppSettings from)
    {
        ScheduleZoom = from.ScheduleZoom;
        AutoUpdate = from.AutoUpdate;
        DavenportCatalogHash = from.DavenportCatalogHash;
        Sites = from.Sites;
        NavLabels = from.NavLabels;
        Home = from.Home;
        ChartHidden = from.ChartHidden;
        Cycle = from.Cycle;
        LayoutTemplate = from.LayoutTemplate;
        PoTable = from.PoTable;
        PoLineTable = from.PoLineTable;
    }

    public string ScheduleFilePath =>
        string.IsNullOrWhiteSpace(ScheduleFolder) || string.IsNullOrWhiteSpace(ScheduleFileName)
            ? ""
            : Path.Combine(ScheduleFolder.Trim(), ScheduleFileName.Trim());

    public string EffectiveDataFolder =>
        string.IsNullOrWhiteSpace(DataFolder) ? SettingsStore.DefaultFolder : DataFolder.Trim();
}

/// <summary>Home page choices.</summary>
public sealed class HomeOptions
{
    public bool Banner { get; set; } = true;
    public string BannerTitle { get; set; } = "";
    public bool Activity { get; set; } = true;
    public List<string> Hidden { get; set; } = new();
    public int Columns { get; set; } = 3;
}

/// <summary>The Davenport cycle time calculator's saved choices.</summary>
public sealed class CycleOptions
{
    /// <summary>The feed gear chart from the shop's machines: each gear set and the seconds per piece it gives.</summary>
    public List<FeedGear> Gears { get; set; } = new();
    /// <summary>The spindle gear chart: each gear set and the spindle RPM it gives.</summary>
    public List<SpindleGear> SpindleGears { get; set; } = new();
    /// <summary>The calculator cards the shop has hidden ("est", "calc", "thr", "charts").</summary>
    public List<string> Hidden { get; set; } = new();
    /// <summary>Percent of the gross rate the shop expects to make, for Net Production per Hour. 100 means no allowance.</summary>
    public int Efficiency { get; set; } = 100;
}

/// <summary>One line of the feed gear chart.</summary>
public sealed class FeedGear
{
    public string Label { get; set; } = "";
    public double Seconds { get; set; }
}

/// <summary>One line of the spindle gear chart.</summary>
public sealed class SpindleGear
{
    public string Label { get; set; } = "";
    public double Rpm { get; set; }
}

/// <summary>One tile on the Tooling page.</summary>
public sealed class WebSite
{
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";
    public string Color { get; set; } = "";
    public string Note { get; set; } = "";
    /// <summary>The logo picture, relative to the data folder (images/sites/...). Blank shows the initials.</summary>
    public string Logo { get; set; } = "";
}

public static class SettingsStore
{
    public static string DefaultFolder { get; } = MoveOldFolder(Environment.SpecialFolder.ApplicationData);

    /// <summary>
    /// The app used to be called "Forman". Its folder is renamed the first time Foreman runs,
    /// so settings, parts, pictures and backups carry over.
    /// </summary>
    internal static string MoveOldFolder(Environment.SpecialFolder root)
    {
        var parent = Environment.GetFolderPath(root);
        var folder = Path.Combine(parent, "Foreman");
        var old = Path.Combine(parent, "Forman");
        try { if (!Directory.Exists(folder) && Directory.Exists(old)) Directory.Move(old, folder); }
        catch { /* if it can't be moved, start fresh rather than fail */ }
        return folder;
    }

    private static string SettingsPath => Path.Combine(DefaultFolder, "settings.json");

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsPath)) ?? new AppSettings();
        }
        catch
        {
            // A damaged settings file should not stop the app from opening.
        }
        return new AppSettings();
    }

    public static void Save(AppSettings settings)
    {
        Directory.CreateDirectory(DefaultFolder);
        var tmp = SettingsPath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(settings, Json));
        File.Move(tmp, SettingsPath, overwrite: true);
    }
}
