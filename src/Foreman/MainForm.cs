using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using Foreman.Core;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Foreman;

/// <summary>
/// The window. The screens are drawn by wwwroot/index.html inside WebView2 (built into Windows 10/11);
/// this class does the file work and talks to the page with small JSON messages.
/// </summary>
public sealed class MainForm : Form
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private readonly WebView2 _web = new() { Dock = DockStyle.Fill };
    private readonly System.Windows.Forms.Timer _autoRefresh = new();
    private readonly DavenportPictures _davenport = new();
    private BrowserFetcher? _browserFetcher;
    private MscPictureFetcher? _mscPictures;
    private readonly HashSet<string> _mscTried = new();
    private bool _fillingMsc;
    private readonly FileServer _files = new();
    private WebSearchPanel? _webSearch;

    private AppSettings _settings = SettingsStore.Load();
    private List<Part> _parts = new();
    private List<Supply> _supplies = new();
    private readonly EstiTrackReader _esti = new();
    private readonly PrintIndex _prints = new() { ReadScan = ScanReader.ReadFileTextAsync };
    private List<JobTools> _jobTooling = new();
    private ScheduleData? _schedule;
    private string? _scheduleError;
    private bool _loadingSchedule;
    private VacationMonth? _vacation;
    private string? _vacationError;
    private bool _loadingVacation;
    private bool _skipNextDiff; // set while reloading right after Foreman saved, so its own edits aren't listed as someone else's

    private readonly SplashForm? _splash;
    private bool _readyRaised;
    private readonly Updater _updater = new();
    private readonly System.Windows.Forms.Timer _updateTimer = new() { Interval = 4 * 60 * 60_000 };

    /// <summary>Raised once, when the first screen has been drawn and Foreman can be shown.</summary>
    public event Action? Ready;

    public MainForm(SplashForm? splash = null)
    {
        _splash = splash;
        Text = "Foreman";
        Width = 1280;
        Height = 800;
        MinimumSize = new Size(900, 560);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.White;
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        Controls.Add(_web);

        _autoRefresh.Tick += async (_, _) => { await ReloadScheduleAsync(onlyIfChanged: true); await ReloadVacationAsync(onlyIfChanged: true); await CheckLinksAsync(); };
        _watchDebounce.Tick += async (_, _) => { _watchDebounce.Stop(); await ReloadScheduleAsync(onlyIfChanged: true); };
        _updateTimer.Tick += async (_, _) => await CheckForUpdateAsync(quiet: true);
    }

    // While Foreman loads, the window is open but parked off screen and kept off the taskbar, so the page can draw
    // completely behind the boot screen. Reveal() then moves it into view in one step.
    private bool _revealed;
    private const int WS_EX_TOOLWINDOW = 0x80, WS_EX_APPWINDOW = 0x40000, GWL_EXSTYLE = -20;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            if (!_revealed) cp.ExStyle = (cp.ExStyle | WS_EX_TOOLWINDOW) & ~WS_EX_APPWINDOW;
            return cp;
        }
    }

    protected override bool ShowWithoutActivation => !_revealed;

    /// <summary>Starts loading while the window is still out of sight behind the boot screen.</summary>
    public void Begin()
    {
        StartPosition = FormStartPosition.Manual;
        Location = new Point(-32000, -32000);
        Show();
        _ = StartAsync();
    }

    /// <summary>Brings the fully drawn window into view, centered, and onto the taskbar.</summary>
    public void Reveal()
    {
        if (_revealed) return;
        _revealed = true;
        var area = Screen.FromPoint(Cursor.Position).WorkingArea;
        var size = new Size(Math.Min(Width, area.Width), Math.Min(Height, area.Height));
        Visible = false;
        var ex = (long)Native.GetWindowLongPtr(Handle, GWL_EXSTYLE);
        Native.SetWindowLongPtr(Handle, GWL_EXSTYLE, (IntPtr)((ex & ~WS_EX_TOOLWINDOW) | WS_EX_APPWINDOW));
        Bounds = new Rectangle(area.Left + (area.Width - size.Width) / 2, area.Top + (area.Height - size.Height) / 2, size.Width, size.Height);
        WindowState = FormWindowState.Maximized; // opens filling the screen; un-maximizing returns to the centered size
        Visible = true;
        Activate();
    }

    private void Status(string text) => _splash?.SetStatus(text);

    private async void RaiseReady()
    {
        if (_readyRaised) return;
        _readyRaised = true;
        await Task.Delay(300); // let the page finish drawing
        Ready?.Invoke();
    }

    private readonly System.Diagnostics.Stopwatch _boot = System.Diagnostics.Stopwatch.StartNew();

    private async Task StartAsync()
    {
        // Read the page out of Foreman.exe while the browser part starts, instead of after.
        var pageHtml = Task.Run(() =>
        {
            using var stream = typeof(MainForm).Assembly.GetManifestResourceStream("Foreman.index.html")!;
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        });
        try
        {
            Status("Starting up…");
            var dataDir = Path.Combine(SettingsStore.MoveOldFolder(Environment.SpecialFolder.LocalApplicationData), "WebView2");
            var env = await CoreWebView2Environment.CreateAsync(null, dataDir);
            await _web.EnsureCoreWebView2Async(env);
            _browserFetcher = new BrowserFetcher(this, env);
            _mscPictures = new MscPictureFetcher(this, env);
            _webSearch = new WebSearchPanel(this, env, Post);
            _webSearch.LogoFound += (tile, bytes, ext) => BeginInvoke(() => SaveSiteLogo(tile, bytes, ext, auto: true));
            Log.Info($"Foreman {AppVersion.Current} started on {Environment.OSVersion}, WebView2 {env.BrowserVersionString} (browser ready in {_boot.Elapsed.TotalSeconds:0.0}s)");
        }
        catch (Exception ex)
        {
            Log.Error("WebView2 failed to start", ex);
            _splash?.Hide();
            MessageBox.Show(
                "Foreman needs the Microsoft Edge WebView2 Runtime, which comes with Windows 10 and 11.\n\n" +
                "If it's missing, install it from https://go.microsoft.com/fwlink/p/?LinkId=2124703\n\n" + ex.Message,
                "Foreman", MessageBoxButtons.OK, MessageBoxIcon.Error);
            Close();
            return;
        }

        var core = _web.CoreWebView2;
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.IsZoomControlEnabled = true;
        core.NewWindowRequested += (_, e) => e.Handled = true; // never open windows outside Foreman
#if !DEBUG
        core.Settings.AreDevToolsEnabled = false;
#endif
        core.WebMessageReceived += async (_, e) =>
        {
            try { await HandleAsync(JsonNode.Parse(e.WebMessageAsJson)!.AsObject()); }
            catch (Exception ex)
            {
                Log.Error("Something went wrong", ex);
                Post(new { type = "toast", text = ex.Message + " (details in Configuration > Log)" });
            }
        };

        _files.Attach(core);

        core.NavigateToString(await pageHtml);

        Status("Loading your parts…");
        MapDataFolder();
        LoadParts();
        await LoadDavenportCatalogAsync();
        ConfigureTimer();
        if (_settings.AutoUpdate) _updateTimer.Start();
    }

    // ---------- Messages from the page ----------

    private async Task HandleAsync(JsonObject m)
    {
        switch ((string?)m["type"])
        {
            case "ready":
                PostState(firstRun: !_settings.SetupDone && (string.IsNullOrEmpty(_settings.ScheduleFilePath) || string.IsNullOrWhiteSpace(_settings.JobFolder)));
                if (!string.IsNullOrEmpty(_settings.ScheduleFilePath))
                {
                    Status("Reading the schedule…");
                    // Show the window once the schedule is in, or after a moment if the share is slow.
                    // The page says "Reading the schedule…" until it arrives, so nobody waits on the boot screen for it.
                    await Task.WhenAny(ReloadScheduleAsync(), Task.Delay(1500));
                }
                _ = ReloadVacationAsync();
                _ = CheckLinksAsync();
                RaiseReady();
                // Read the words in the prints a little after start, so it never slows the boot or the schedule.
                _ = Task.Delay(20_000).ContinueWith(_ => _prints.Refresh(_settings.JobFolder));
                _ = FillMscPicturesAsync();
                Log.Info($"Boot: window ready in {_boot.Elapsed.TotalSeconds:0.0}s");
                if (_settings.AutoUpdate) _ = Task.Delay(4000).ContinueWith(_ => BeginInvoke(async () => await CheckForUpdateAsync(quiet: true)));
                break;

            case "reloadSchedule":
                await ReloadScheduleAsync();
                break;

            case "chooseSiteLogo":
            {
                using var dlg = new OpenFileDialog { Title = "Choose the website's logo", Filter = "Pictures|*.png;*.jpg;*.jpeg;*.svg;*.webp;*.gif;*.bmp;*.ico|All files|*.*" };
                if (dlg.ShowDialog(this) != DialogResult.OK) break;
                var ext = Path.GetExtension(dlg.FileName).ToLowerInvariant();
                if (ext is not (".png" or ".jpg" or ".jpeg" or ".svg" or ".webp" or ".gif" or ".bmp" or ".ico")) { Post(new { type = "toast", text = "That isn't a picture file." }); break; }
                SaveSiteLogo((string?)m["url"] ?? "", await File.ReadAllBytesAsync(dlg.FileName), ext, auto: false);
                break;
            }

            case "saveSites":
                _settings.Sites = m["sites"].Deserialize<List<WebSite>>(Web) ?? new();
                SettingsStore.Save(_settings);
                break;

            case "copyText":
                Clipboard.SetText((string?)m["text"] is { Length: > 0 } copyText ? copyText : " ");
                Post(new { type = "toast", text = (string?)m["toast"] ?? "Copied" });
                break;

            case "saveJobTooling":
                _jobTooling = m["jobs"].Deserialize<List<JobTools>>(Web) ?? new();
                // A tool added from a product page: save its picture next to the parts pictures.
                if (m["pictureFor"] is { } pf && (string?)pf["imageUrl"] is { Length: > 0 } jtImg && Uri.TryCreate(jtImg, UriKind.Absolute, out var jtUri) && jtUri.Scheme is "http" or "https")
                {
                    var jtJob = ((string?)pf["job"] ?? "").Trim();
                    var jtPn = ((string?)pf["partNumber"] ?? "").Trim();
                    var tool = _jobTooling.FirstOrDefault(j => string.Equals(j.Job.Trim(), jtJob, StringComparison.OrdinalIgnoreCase))?
                        .Tools.FirstOrDefault(t => string.Equals(t.PartNumber.Trim(), jtPn, StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(t.Picture));
                    if (tool is not null && await KeepWebPictureAsync(jtImg) is { } jtPic) tool.Picture = jtPic;
                }
                new JobToolingStore(_settings.EffectiveDataFolder).Save(_jobTooling);
                PostState();
                if ((string?)m["toast"] is { Length: > 0 } jtText) Post(new { type = "toast", text = jtText });
                _ = FillMscPicturesAsync();
                break;

            case "saveSupplies":
                _supplies = m["supplies"].Deserialize<List<Supply>>(Web) ?? new();
                // An item added from a product page: save its picture next to the parts pictures.
                if (m["pictureFor"] is { } spf && (string?)spf["imageUrl"] is { Length: > 0 } supImg && Uri.TryCreate(supImg, UriKind.Absolute, out var supUri) && supUri.Scheme is "http" or "https")
                {
                    var supPn = ((string?)spf["partNumber"] ?? "").Trim();
                    var supName = ((string?)spf["name"] ?? "").Trim();
                    var item = _supplies.FirstOrDefault(x => string.IsNullOrEmpty(x.Picture) && (supPn.Length > 0
                        ? string.Equals(x.PartNumber.Trim(), supPn, StringComparison.OrdinalIgnoreCase)
                        : string.Equals(x.Name.Trim(), supName, StringComparison.OrdinalIgnoreCase)));
                    if (item is not null && await KeepWebPictureAsync(supImg) is { } supPic) item.Picture = supPic;
                }
                new SuppliesStore(_settings.EffectiveDataFolder).Save(_supplies);
                PostState();
                if ((string?)m["toast"] is { Length: > 0 } supText) Post(new { type = "toast", text = supText });
                _ = FillMscPicturesAsync();
                break;

            case "saveParts":
            {
                var incoming = m["parts"].Deserialize<List<Part>>(Web) ?? new();
                // Never lose a saved picture to an older copy of the list from the page (a Davenport
                // picture can be saved while a part's window is still open). Foreman has no "remove picture".
                var hadPictures = _parts.Where(x => !string.IsNullOrWhiteSpace(x.Picture))
                    .GroupBy(x => x.PartNumber.Trim(), StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First().Picture, StringComparer.OrdinalIgnoreCase);
                foreach (var inPart in incoming)
                    if (string.IsNullOrWhiteSpace(inPart.Picture) && hadPictures.TryGetValue(inPart.PartNumber.Trim(), out var keptPicture)) inPart.Picture = keptPicture;
                _parts = incoming;
                new PartsStore(_settings.EffectiveDataFolder).Save(_parts);
                PostState();
                Post(new { type = "toast", text = "Saved" });
                break;
            }

            case "saveSettings":
                var newSettings = m["settings"].Deserialize<AppSettings>(Web) ?? new();
                newSettings.KeepInternal(_settings);
                var dataMoved = !string.Equals(newSettings.EffectiveDataFolder, _settings.EffectiveDataFolder, StringComparison.OrdinalIgnoreCase);
                SettingsStore.Save(newSettings);
                _settings = newSettings;
                if (dataMoved) { MapDataFolder(); LoadParts(); }
                _prints.Refresh(_settings.JobFolder, soon: true);
                ConfigureTimer();
                await ReloadScheduleAsync();
                await ReloadVacationAsync();
                await CheckLinksAsync();
                break;

            case "testSchedule":
                await TestAsync(m["settings"].Deserialize<AppSettings>(Web) ?? new());
                break;

            case "listFiles":
                var folder = (string?)m["folder"] ?? "";
                var files = await Task.Run(() => ScheduleReader.ListExcelFiles(folder).ToList());
                Post(new { type = "files", files });
                break;

            case "browseFolder":
                if (PickFolder("Choose the folder that holds the shop schedule", (string?)m["current"]) is { } picked)
                    Post(new { type = "folderPicked", path = picked });
                break;

            case "browseDataFolder":
                if (PickFolder("Choose where Foreman saves the parts list", (string?)m["current"]) is { } data)
                    Post(new { type = "dataFolderPicked", path = data });
                break;

            case "browseEstiFolder":
                if (PickFolder("Choose EstiTrack's data folder (the one with the .dbf files)", (string?)m["current"] ?? _settings.EstiTrackFolder) is { } esti)
                {
                    if ((string?)m["from"] == "pos")
                    {
                        _settings.EstiTrackFolder = esti; _settings.PoTable = ""; _settings.PoLineTable = "";
                        SettingsStore.Save(_settings);
                        PostState();
                        await LoadPosAsync();
                        await CheckLinksAsync();
                    }
                    else Post(new { type = "estiFolderPicked", path = esti });
                }
                break;

            case "loadPos":
                _posAll = (bool?)m["all"] ?? _posAll;
                await LoadPosAsync();
                break;

            case "poDetail":
            {
                var rec = (int?)m["record"] ?? 0;
                var s = _settings;
                try
                {
                    var d = await Task.Run(() => _esti.Detail(s.EstiTrackFolder, (string?)m["header"] ?? s.PoTable, (string?)m["lines"] ?? s.PoLineTable, rec));
                    Post(new { type = "poDetail", record = rec, po = d.Po, fields = d.Fields.Select(f => new { label = f.Label, field = f.Field, value = f.Value }), lineColumns = d.LineColumns, lines = d.Lines });
                }
                catch (Exception ex)
                {
                    if (ex is not EstiTrackException) Log.Error($"EstiTrack: couldn't read PO record {rec}", ex);
                    Post(new { type = "poDetail", record = rec, error = ex is EstiTrackException ? ex.Message : Friendly(ex) });
                }
                break;
            }

            case "estiTables":
            {
                var folderNow = _settings.EstiTrackFolder;
                try
                {
                    var tables = await Task.Run(() => EstiTrackReader.ListTables(folderNow.Trim()));
                    var (gh, gl) = EstiTrackReader.Guess(tables);
                    Post(new { type = "estiTables", tables = tables.Select(t => new { t.Name, t.Records, t.Fields, t.Modified }), guessHeader = gh?.Name ?? "", guessLines = gl?.Name ?? "" });
                }
                catch (Exception ex)
                {
                    Log.Error("EstiTrack: couldn't list the tables", ex);
                    Post(new { type = "estiTables", tables = Array.Empty<object>(), error = Friendly(ex) });
                }
                break;
            }

            case "pickPoTables":
                _settings.PoTable = ((string?)m["header"] ?? "").Trim();
                _settings.PoLineTable = ((string?)m["lines"] ?? "").Trim();
                SettingsStore.Save(_settings);
                await LoadPosAsync();
                break;

            case "browseJobFolder":
                if (PickFolder("Choose the folder Job Prints and Layouts should search", (string?)m["current"]) is { } jobs)
                    Post(new { type = "jobFolderPicked", path = jobs });
                break;

            case "findJobFiles":
                var query = (string?)m["query"] ?? "";
                var root = _settings.JobFolder;
                try
                {
                    var found = await Task.Run(() => JobFiles.Find(root, query));
                    Post(new
                    {
                        type = "jobFiles", query,
                        items = found.Select(f => new { f.Name, f.Where, f.IsFolder, f.Path, modified = f.Modified.ToString("g"), network = JobFiles.IsNetwork(f.Path) }),
                    });
                }
                catch (Exception ex)
                {
                    Log.Error($"Prints and layouts: search for {query} failed", ex);
                    Post(new { type = "jobFiles", query, items = Array.Empty<object>(), error = Friendly(ex) });
                }
                break;

            case "findSize":
            {
                var typed = (string?)m["query"] ?? "";
                var size = SizeSearch.Parse(typed);
                if (size is null) { Post(new { type = "sizeHits", query = typed, label = (string?)null }); break; }
                var jobRoot = _settings.JobFolder;
                if (string.IsNullOrWhiteSpace(jobRoot)) { Post(new { type = "sizeHits", query = typed, label = size.Label, kind = size.Kind, items = Array.Empty<object>(), error = "Pick the prints and layouts folder in Configuration." }); break; }
                _prints.Refresh(jobRoot, soon: true);
                var hits = await Task.Run(() => _prints.Search(jobRoot, size));
                var st = _prints.Now();
                Post(new
                {
                    type = "sizeHits", query = typed, label = size.Label, kind = size.Kind,
                    items = hits.Select(h => new { h.Name, h.Where, isFolder = false, h.Path, modified = h.Modified.ToString("g"), h.Snippet, h.At, h.Length, h.Count, h.How, network = JobFiles.IsNetwork(h.Path) }),
                    reading = new { st.Running, st.Done, st.Total, st.Files, st.Scanned, st.Unreadable, st.Error },
                });
                break;
            }

            case "listDir":
            {
                var jobRoot = _settings.JobFolder;
                var want = (string?)m["path"] ?? "";
                if (string.IsNullOrWhiteSpace(jobRoot)) { Post(new { type = "dir", error = "Pick the prints and layouts folder in Configuration." }); break; }
                try
                {
                    var (dirPath, entries, truncated) = await Task.Run(() => JobFiles.List(jobRoot, want));
                    var top = Path.GetFullPath(jobRoot.Trim()).TrimEnd('\\', '/');
                    // Breadcrumbs from the job folder down to this folder.
                    var crumbs = new List<object> { new { name = Path.GetFileName(top) is { Length: > 0 } tn ? tn : top, path = "" } };
                    var rel = Path.GetRelativePath(top, dirPath);
                    if (rel != ".")
                    {
                        var acc = top;
                        foreach (var part in rel.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
                        { acc = Path.Combine(acc, part); crumbs.Add(new { name = part, path = acc }); }
                    }
                    Post(new
                    {
                        type = "dir", path = rel == "." ? "" : dirPath, crumbs, truncated, network = JobFiles.IsNetwork(dirPath),
                        entries = entries.Select(e => new { e.Name, e.IsFolder, e.Path, e.Size, modified = RecentFiles.When(e.Modified), ticks = e.Modified.Ticks }),
                    });
                }
                catch (Exception ex)
                {
                    Log.Error($"Prints and layouts: couldn't list {want}", ex);
                    Post(new { type = "dir", path = want, error = Friendly(ex) });
                }
                break;
            }

            case "renameEntry":
            {
                var from = (string?)m["path"] ?? "";
                try
                {
                    var to = await Task.Run(() => JobFiles.Rename(_settings.JobFolder, from, (string?)m["name"] ?? ""));
                    Log.Info($"Prints and layouts: renamed {from} to {Path.GetFileName(to)}");
                    var recent = RecentFiles.Load().Select(r => string.Equals(r.Path, from, StringComparison.OrdinalIgnoreCase) ? r with { Path = to, Name = Path.GetFileName(to) } : r).ToList();
                    RecentFiles.Save(recent);
                    Post(new { type = "recent", recent = RecentForPage() });
                    Post(new { type = "entryChanged", toast = "Renamed to " + Path.GetFileName(to) });
                }
                catch (Exception ex)
                {
                    Log.Error($"Prints and layouts: rename of {from} failed", ex);
                    Post(new { type = "toast", text = "Couldn't rename: " + Friendly(ex) });
                }
                break;
            }

            case "deleteEntry":
            {
                var victim = (string?)m["path"] ?? "";
                try
                {
                    await Task.Run(() => JobFiles.Delete(_settings.JobFolder, victim));
                    Log.Info($"Prints and layouts: deleted {victim}");
                    RecentFiles.Save(RecentFiles.Load().Where(r => !string.Equals(r.Path, victim, StringComparison.OrdinalIgnoreCase)).ToList());
                    Post(new { type = "recent", recent = RecentForPage() });
                    Post(new { type = "entryChanged", toast = "Deleted " + Path.GetFileName(victim) });
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    Log.Error($"Prints and layouts: delete of {victim} failed", ex);
                    Post(new { type = "toast", text = "Couldn't delete: " + Friendly(ex) });
                }
                break;
            }

            case "openJobFile":
                var target = (string?)m["path"] ?? "";
                if (JobFiles.IsInside(_settings.JobFolder, target) && (File.Exists(target) || Directory.Exists(target)))
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(target) { UseShellExecute = true });
                    RecentFiles.Add(new RecentFile(
                        (string?)m["name"] ?? Path.GetFileName(target), (string?)m["where"] ?? "",
                        Directory.Exists(target), target, DateTime.Now));
                    Post(new { type = "recent", recent = RecentForPage() });
                }
                else
                    Post(new { type = "toast", text = "That file isn't there anymore." });
                break;

            case "newLayout":
            {
                var folderPath = (string?)m["folder"] ?? "";
                var jobWanted = ((string?)m["job"] ?? "").Trim();
                if (folderPath.Length == 0 && jobWanted.Length > 0 && !string.IsNullOrWhiteSpace(_settings.JobFolder))
                {
                    // From the New layout button: save in the job's own folder when there is one.
                    var jobRoot2 = _settings.JobFolder;
                    var hit = await Task.Run(() => JobFiles.Find(jobRoot2, jobWanted).FirstOrDefault(f => f.IsFolder));
                    folderPath = hit?.Path ?? "";
                    if (folderPath.Length == 0)
                    {
                        var parent = (string?)m["fallback"] is { Length: > 0 } fb ? fb : jobRoot2;
                        if ((bool?)m["makeFolder"] == true)
                        {
                            try { folderPath = await Task.Run(() => JobFiles.CreateFolder(jobRoot2, parent, jobWanted)); Log.Info($"Layouts: made the job folder {folderPath}"); }
                            catch (Exception ex) { Post(new { type = "layoutProblem", text = "Couldn't make the job folder: " + Friendly(ex) }); break; }
                            Post(new { type = "entryChanged" });
                        }
                        else folderPath = parent;
                    }
                }
                if (folderPath.Length == 0) folderPath = _settings.JobFolder;
                if (!JobFiles.IsInside(_settings.JobFolder, folderPath) || !Directory.Exists(folderPath))
                { Post(new { type = "toast", text = "Set the prints and layouts folder in Configuration first." }); break; }
                try
                {
                    var blank = await WordConvert.TemplateBytesAsync(_settings.LayoutTemplate); // makes sure the blank can be read before anyone types
                    var job = (string?)m["job"] ?? "";
                    var fields = new Dictionary<string, string> { ["job"] = job, ["date"] = DateTime.Now.ToString("M/d/yyyy") };
                    var row = ScheduleRowFor(job);
                    if (row.TryGetValue("rod", out var rod)) fields["material"] = rod;
                    Post(new { type = "layoutOpen", path = (string?)null, folder = folderPath, name = (job.Length > 0 ? job + " " : "") + "Layout.docx", fields, sketch = "", approvals = Core.LayoutSheet.ReadApprovals(blank) });
                }
                catch (Exception ex)
                {
                    Log.Error("Layouts: couldn't get the blank layout ready", ex);
                    Post(new { type = "layoutProblem", text = Friendly(ex) });
                }
                break;
            }

            case "saveLayout":
            {
                var existing = (string?)m["path"];
                var folderPath = (string?)m["folder"] ?? "";
                var name = ((string?)m["name"] ?? "").Trim();
                try
                {
                    if (!JobFiles.IsInside(_settings.JobFolder, folderPath)) throw new InvalidOperationException("Layouts can only be saved inside the prints and layouts folder.");
                    if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) throw new InvalidOperationException("That file name can't be used. Leave out \\ / : * ? \" < > |");
                    if (!name.EndsWith(".docx", StringComparison.OrdinalIgnoreCase)) name += ".docx";
                    var layoutPath = Path.Combine(folderPath, name);
                    var layoutData = new Core.LayoutSheet.Data
                    {
                        Fields = m["fields"].Deserialize<Dictionary<string, string>>(Web) ?? new(),
                        Sketch = (string?)m["sketch"] ?? "",
                    };
                    byte[] start;
                    bool sameFile = existing is not null && string.Equals(Path.GetFullPath(existing), Path.GetFullPath(layoutPath), StringComparison.OrdinalIgnoreCase);
                    if (existing is not null && File.Exists(existing) && JobFiles.IsInside(_settings.JobFolder, existing))
                        start = await Task.Run(() => WordConvert.ReadShared(existing)); // keeps anything typed in Word too
                    else
                        start = await WordConvert.TemplateBytesAsync(_settings.LayoutTemplate);
                    if (!sameFile && File.Exists(layoutPath))
                        throw new InvalidOperationException($"There's already a file called {name} in that folder. Pick another name.");
                    var bytes = await Task.Run(() => Core.LayoutSheet.Fill(start, layoutData));
                    await Task.Run(() =>
                    {
                        if (File.Exists(layoutPath))
                        {
                            var backups = Path.Combine(Core.SettingsStore.DefaultFolder, "Layout backups");
                            Directory.CreateDirectory(backups);
                            File.Copy(layoutPath, Path.Combine(backups, $"{Path.GetFileNameWithoutExtension(name)} {DateTime.Now:yyyy-MM-dd HHmmss}.docx"), true);
                        }
                        var temp = layoutPath + ".foreman-tmp";
                        File.WriteAllBytes(temp, bytes);
                        File.Move(temp, layoutPath, overwrite: true);
                    });
                    if (existing is not null && !sameFile && File.Exists(existing) && JobFiles.IsInside(_settings.JobFolder, existing))
                        Log.Info($"Layouts: saved {existing} under a new name, {layoutPath}");
                    Log.Info($"Layouts: saved {layoutPath}");
                    RecentFiles.Add(new RecentFile(name, Path.GetFileName(folderPath), false, layoutPath, DateTime.Now));
                    Post(new { type = "recent", recent = RecentForPage() });
                    var replaced = false;
                    if ((string?)m["replaceScan"] is { Length: > 0 } scan && File.Exists(scan) && JobFiles.IsInside(_settings.JobFolder, scan)
                        && !string.Equals(Path.GetFullPath(scan), Path.GetFullPath(layoutPath), StringComparison.OrdinalIgnoreCase))
                    {
                        // Clean Up's "Replace old layout": keep a copy of the scan, then take it out of the job folder.
                        try
                        {
                            var backups = Path.Combine(Core.SettingsStore.DefaultFolder, "Layout backups");
                            Directory.CreateDirectory(backups);
                            await Task.Run(() => File.Copy(scan, Path.Combine(backups, $"{Path.GetFileNameWithoutExtension(scan)} {DateTime.Now:yyyy-MM-dd HHmmss}{Path.GetExtension(scan)}"), true));
                            await Task.Run(() => JobFiles.Delete(_settings.JobFolder, scan));
                            RecentFiles.Save(RecentFiles.Load().Where(r => !string.Equals(r.Path, scan, StringComparison.OrdinalIgnoreCase)).ToList());
                            Log.Info($"Clean Up: replaced {scan} with {layoutPath}");
                            replaced = true;
                        }
                        catch (Exception ex)
                        {
                            Log.Error($"Clean Up: saved {layoutPath} but couldn't remove {scan}", ex);
                            Post(new { type = "toast", text = "Saved the clean layout, but couldn't remove the old scan: " + Friendly(ex) });
                        }
                    }
                    Post(new { type = "layoutSaved", path = layoutPath, name, replaced });
                    Post(new { type = "entryChanged", toast = replaced ? "Saved " + name + " and removed the old scan" : "Saved " + name });
                }
                catch (IOException ex) when ((ex.HResult & 0xFFFF) is 32 or 33)
                {
                    Post(new { type = "layoutProblem", text = "Someone has that layout open in Word, so Foreman didn't save. Your typing is still here. Save again once it's closed." });
                }
                catch (Exception ex)
                {
                    Log.Error($"Layouts: couldn't save {name}", ex);
                    Post(new { type = "layoutProblem", text = "Couldn't save the layout: " + Friendly(ex) });
                }
                break;
            }

            case "readScan":
            {
                try
                {
                    var url = (string?)m["image"] ?? "";
                    var comma = url.IndexOf(',');
                    if (!url.StartsWith("data:image/") || comma < 0) throw new InvalidOperationException("No picture of the page came through.");
                    var bytes = Convert.FromBase64String(url[(comma + 1)..]);
                    var (words, angle, lang) = await ScanReader.ReadAsync(bytes);
                    Log.Info($"Clean Up: read {words.Count} words ({lang}), page turned {angle:0.0}°");
                    var approvals = new List<List<string>>();
                    try { approvals = Core.LayoutSheet.ReadApprovals(await WordConvert.TemplateBytesAsync(_settings.LayoutTemplate)); } catch { /* the save step says what's wrong with the blank */ }
                    Post(new { type = "scanRead", words = words.Select(w => new { text = w.Text, x = w.X, y = w.Y, w = w.W, h = w.H, line = w.Line }), angle, approvals });
                }
                catch (Exception ex)
                {
                    Log.Error("Clean Up: couldn't read the scan", ex);
                    Post(new { type = "scanRead", error = Friendly(ex) });
                }
                break;
            }

            case "createFolder":
            {
                try
                {
                    var made = await Task.Run(() => JobFiles.CreateFolder(_settings.JobFolder, (string?)m["parent"] is { Length: > 0 } p ? p : _settings.JobFolder, (string?)m["name"] ?? ""));
                    Log.Info($"Prints and layouts: made the folder {made}");
                    Post(new { type = "folderCreated", path = made });
                    Post(new { type = "entryChanged", toast = "Made the folder " + Path.GetFileName(made) });
                }
                catch (Exception ex)
                {
                    Log.Error("Prints and layouts: couldn't make a folder", ex);
                    Post(new { type = "toast", text = "Couldn't make the folder: " + Friendly(ex) });
                }
                break;
            }

            case "chooseLayoutTemplate":
            {
                using var dlg = new OpenFileDialog { Title = "Choose the blank layout (set-up sheet)", Filter = "Word files|*.doc;*.docx|All files|*.*" };
                if (dlg.ShowDialog(this) != DialogResult.OK) break;
                _settings.LayoutTemplate = dlg.FileName;
                SettingsStore.Save(_settings);
                try { File.Delete(WordConvert.CachedTemplate); } catch { }
                Post(new { type = "layoutTemplatePicked", path = dlg.FileName });
                _ = CheckLinksAsync();
                break;
            }

            case "chooseSketch":
            {
                using var dlg = new OpenFileDialog { Title = "Choose a sketch or picture of the part", Filter = "Pictures|*.png;*.jpg;*.jpeg;*.gif;*.bmp|All files|*.*" };
                if (dlg.ShowDialog(this) != DialogResult.OK) break;
                var ext = Path.GetExtension(dlg.FileName).ToLowerInvariant();
                var mime = ext switch { ".png" => "png", ".gif" => "gif", ".bmp" => "bmp", ".jpg" or ".jpeg" => "jpeg", _ => "" };
                if (mime.Length == 0) { Post(new { type = "toast", text = "Pick a PNG, JPG, GIF or BMP picture." }); break; }
                if (new FileInfo(dlg.FileName).Length > 15_000_000) { Post(new { type = "toast", text = "That picture is too big (over 15 MB)." }); break; }
                Post(new { type = "sketchPicked", sketch = $"data:image/{mime};base64,{Convert.ToBase64String(File.ReadAllBytes(dlg.FileName))}" });
                break;
            }

            case "viewFile":
            {
                // Show a print or picture in Foreman's own viewer. Other file types, and folders, open the usual way.
                var path = (string?)m["path"] ?? "";
                if (!JobFiles.IsInside(_settings.JobFolder, path) || !File.Exists(path))
                {
                    Post(new { type = "toast", text = "That file isn't there anymore." });
                    break;
                }
                RecentFiles.Add(new RecentFile((string?)m["name"] ?? Path.GetFileName(path), (string?)m["where"] ?? "", false, path, DateTime.Now));
                Post(new { type = "recent", recent = RecentForPage() });
                var kind = FileServer.KindOf(path);
                if (Path.GetExtension(path).Equals(".docx", StringComparison.OrdinalIgnoreCase))
                {
                    // A set-up sheet saved by Foreman (or typed in Word from the blank) opens in Foreman's layout editor.
                    var bytes = await Task.Run(() => WordConvert.ReadShared(path));
                    if (Core.LayoutSheet.IsLayout(bytes))
                    {
                        var sheet = Core.LayoutSheet.Read(bytes);
                        Post(new { type = "layoutOpen", path, folder = Path.GetDirectoryName(path), name = Path.GetFileName(path), fields = sheet.Fields, sketch = sheet.Sketch, approvals = sheet.Approvals });
                        break;
                    }
                }
                if (kind.Length == 0)
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
                    break;
                }
                Post(new { type = "viewerOpen", url = _files.Register(path), kind, name = Path.GetFileName(path), where = (string?)m["where"] ?? "", path });
                break;
            }

            case "choosePicture":
                ChoosePicture();
                break;

            case "davenportPicture":
                await FetchDavenportPictureAsync((string?)m["part"] ?? "");
                break;

            case "importCatalog":
            {
                using var stream = typeof(MainForm).Assembly.GetManifestResourceStream("Foreman.davenport-catalog.csv")!;
                using var reader = new StreamReader(stream);
                ImportParts(reader, "the Davenport catalog");
                break;
            }

            case "pageLog":
                var pageText = "Page: " + ((string?)m["text"] ?? "");
                if ((string?)m["level"] == "error") Log.Error(pageText); else Log.Warn(pageText);
                break;

            case "importCsv":
            {
                using var dlg = new OpenFileDialog
                {
                    Title = "Choose a parts list",
                    Filter = "Parts lists and catalog packs|*.csv;*.txt;*.zip|All files|*.*",
                };
                if (dlg.ShowDialog(this) != DialogResult.OK) break;
                if (Path.GetExtension(dlg.FileName).Equals(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    Post(new { type = "toast", text = "Importing the catalog pack. This can take a minute…" });
                    await ImportPackAsync(dlg.FileName);
                }
                else
                {
                    using var reader = new StreamReader(dlg.FileName);
                    ImportParts(reader, Path.GetFileName(dlg.FileName));
                }
                break;
            }

            case "getLog":
                Post(new { type = "log", lines = Log.Tail(), path = Log.FilePath });
                break;

            case "clearLog":
                Log.Clear();
                Log.Info("Log cleared");
                Post(new { type = "log", lines = Log.Tail(), path = Log.FilePath });
                break;

            case "openLogFile":
                if (File.Exists(Log.FilePath))
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Log.FilePath) { UseShellExecute = true });
                break;

            case "copyLog":
                Clipboard.SetText(string.Join(Environment.NewLine, Log.Tail(300).AsEnumerable().Reverse()) is { Length: > 0 } text ? text : "(log is empty)");
                Post(new { type = "toast", text = "Copied the log. Paste it in a message to send it." });
                break;

            case "saveTheme":
                _settings.Theme = (string?)m["theme"] == "blue" ? "blue" : "";
                SettingsStore.Save(_settings);
                break;

            case "clearActivity":
                ActivityLog.Clear();
                PostState();
                break;

            case "saveNavLabels":
                _settings.NavLabels = m["labels"].Deserialize<Dictionary<string, string>>(Web) ?? new();
                SettingsStore.Save(_settings);
                break;

            case "saveChartHidden":
                _settings.ChartHidden = m["hidden"].Deserialize<Dictionary<string, List<int>>>(Web) ?? new();
                SettingsStore.Save(_settings);
                break;

            case "saveCycle":
                _settings.Cycle = m["cycle"].Deserialize<CycleOptions>(Web) ?? new();
                SettingsStore.Save(_settings);
                break;

            case "saveHome":
                _settings.Home = m["home"].Deserialize<HomeOptions>(Web) ?? new();
                SettingsStore.Save(_settings);
                break;

            case "saveScheduleZoom":
                _settings.ScheduleZoom = Math.Clamp((double?)m["zoom"] ?? 1, 0, 2);
                SettingsStore.Save(_settings);
                break;

            case "checkUpdate":
                await CheckForUpdateAsync(quiet: false);
                break;

            case "installUpdate":
                await InstallUpdateAsync();
                break;

            case "saveUpdateToken":
                Updater.SaveToken((string?)m["token"] ?? "");
                PostState();
                await CheckForUpdateAsync(quiet: false);
                break;

            case "saveAutoUpdate":
                _settings.AutoUpdate = (bool?)m["on"] ?? true;
                SettingsStore.Save(_settings);
                if (_settings.AutoUpdate) _updateTimer.Start(); else _updateTimer.Stop();
                break;

            case "openUrl":
                // Only GitHub pages for Foreman (release notes, the token page) open in the browser.
                if ((string?)m["url"] is { } openUrl && openUrl.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase))
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(openUrl) { UseShellExecute = true });
                break;

            case "saveGlass":
                _settings.Glass = (bool?)m["glass"] ?? true;
                SettingsStore.Save(_settings);
                break;

            case "saveNavOrder":
                _settings.NavOrder = m["order"].Deserialize<List<string>>(Web) ?? new();
                SettingsStore.Save(_settings);
                break;

            case "webShow":
            {
                _webSearch?.WantLogo((string?)m["wantLogo"]);
                var webQuery = ((string?)m["query"] ?? "").Trim();
                var url = webQuery.Length > 0 ? WebSearchPanel.SearchUrl(webQuery) : (string?)m["url"];
                if (_webSearch is not null) await _webSearch.ShowAsync(url, ReadRect(m["rect"]));
                break;
            }
            case "webGrab":
            {
                string? json = null;
                try { if (_webSearch is not null) json = await _webSearch.ReadProductAsync(); }
                catch (Exception ex) { Log.Warn("Add from web: couldn't read the page: " + ex.Message); }
                if (json is null) { Post(new { type = "productGrabbed", ok = false }); break; }
                Log.Info("Add from web: read " + (_webSearch?.CurrentUrl ?? ""));
                Post(new { type = "productGrabbed", ok = true, product = JsonNode.Parse(json) });
                break;
            }

            case "addPartFromWeb":
            {
                var part = m["part"].Deserialize<Part>(Web);
                if (part is null || string.IsNullOrWhiteSpace(part.PartNumber)) break;
                var imageUrl = (string?)m["imageUrl"];
                if (string.IsNullOrEmpty(part.Picture) && !string.IsNullOrWhiteSpace(imageUrl) && Uri.TryCreate(imageUrl, UriKind.Absolute, out var iu) && iu.Scheme is "http" or "https")
                {
                    var pic = await WebSearchPanel.DownloadPictureAsync(imageUrl, _webSearch?.CurrentUrl);
                    if (pic is { } got)
                    {
                        var dir = Path.Combine(_settings.EffectiveDataFolder, "images");
                        Directory.CreateDirectory(dir);
                        var name = Guid.NewGuid().ToString("N")[..12] + got.Ext;
                        await File.WriteAllBytesAsync(Path.Combine(dir, name), got.Bytes);
                        part.Picture = "images/" + name;
                    }
                }
                var at = _parts.FindIndex(p => string.Equals(p.PartNumber.Trim(), part.PartNumber.Trim(), StringComparison.OrdinalIgnoreCase));
                if (at >= 0)
                {
                    // Keep what the shop already wrote down; only fill blanks and update the price.
                    var old = _parts[at];
                    if (string.IsNullOrWhiteSpace(old.Description)) old.Description = part.Description;
                    if (!string.IsNullOrWhiteSpace(part.Price)) old.Price = part.Price;
                    if (string.IsNullOrWhiteSpace(old.Picture)) old.Picture = part.Picture;
                }
                else _parts.Add(part);
                _parts.Sort((a, b) => string.Compare(a.PartNumber, b.PartNumber, StringComparison.OrdinalIgnoreCase));
                new PartsStore(_settings.EffectiveDataFolder).Save(_parts);
                PostState();
                Post(new { type = "toast", text = at >= 0 ? $"Updated {part.PartNumber} in {(string?)m["label"] ?? "Davenport Parts"}" : $"Added {part.PartNumber} to {(string?)m["label"] ?? "Davenport Parts"}" });
                break;
            }

            case "webBounds": _webSearch?.SetBounds(ReadRect(m["rect"])); break;
            case "webHide": _webSearch?.Hide(); break;
            case "webBack": _webSearch?.Back(); break;
            case "webForward": _webSearch?.Forward(); break;
            case "webReload": _webSearch?.Reload(); break;

            case "pastePicture":
                PastePicture((string?)m["dataUrl"] ?? "");
                break;

            case "clearRecent":
                RecentFiles.Save(new());
                Post(new { type = "recent", recent = RecentForPage() });
                break;

            case "saveSchedule":
                await SaveScheduleAsync(m);
                break;

            case "reloadVacation":
                await ReloadVacationAsync(onlyIfChanged: (bool?)m["quiet"] == true);
                break;

            case "browseVacationFile":
            {
                using var dlg = new OpenFileDialog { Title = "Choose the vacation calendar", Filter = "Excel workbooks|*.xlsx;*.xlsm;*.xls;*.xlsb|All files|*.*" };
                var current = (string?)m["current"];
                if (!string.IsNullOrWhiteSpace(current) && Path.GetDirectoryName(current) is { } dir && Directory.Exists(dir)) dlg.InitialDirectory = dir;
                if (dlg.ShowDialog(this) == DialogResult.OK) Post(new { type = "vacationFilePicked", path = dlg.FileName });
                break;
            }

            case "openBackups":
                Directory.CreateDirectory(ScheduleWriter.BackupFolder);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(ScheduleWriter.BackupFolder) { UseShellExecute = true });
                break;

            case "openScheduleCopy":
                OpenScheduleCopy();
                break;

            case "printSchedule":
                PrintScheduleInExcel();
                break;
        }
    }

    private async Task SaveScheduleAsync(JsonObject m)
    {
        var loaded = _schedule;
        if (loaded is null) { Post(new { type = "scheduleSaveFailed", message = "The schedule isn't loaded." }); return; }
        var edits = (m["edits"]?.AsArray() ?? new JsonArray())
            .Select(e => new CellEdit((int)e!["row"]!, (int)e["column"]!, (string?)e["old"] ?? "", (string?)e["new"] ?? "", (string?)e["fill"], (bool?)e["bold"]))
            .ToList();
        var newRows = (m["newRows"]?.AsArray() ?? new JsonArray())
            .Select(r => r!.AsArray().Select(v => (string?)v ?? "").ToArray())
            .ToList();

        _loadingSchedule = true; // no auto-refresh in the middle of a save
        try
        {
            var result = await Task.Run(() => ScheduleWriter.Save(_settings, loaded, new ScheduleChanges(edits, newRows)));
            Log.Info($"Schedule: saved {result.CellsChanged} cell(s) and {result.RowsAdded} new row(s) to {loaded.FilePath}. Backup: {result.BackupPath}");
            _loadingSchedule = false;
            _skipNextDiff = true;
            await ReloadScheduleAsync();
            Post(new { type = "scheduleSaved", cells = result.CellsChanged, rows = result.RowsAdded });
        }
        catch (ScheduleSaveException ex)
        {
            Log.Warn($"Schedule: didn't save. {ex.Message}");
            Post(new { type = "scheduleSaveFailed", message = ex.Message });
        }
        catch (Exception ex)
        {
            Log.Error($"Schedule: saving to {loaded.FilePath} failed", ex);
            Post(new { type = "scheduleSaveFailed", message = "Saving didn't work: " + Friendly(ex) + " The schedule wasn't changed. Details are in Configuration > Log." });
        }
        finally
        {
            _loadingSchedule = false;
        }
    }

    private async Task ReloadVacationAsync(bool onlyIfChanged = false)
    {
        if (_loadingVacation) return;
        var path = _settings.VacationFile?.Trim() ?? "";
        if (path.Length == 0) { _vacation = null; _vacationError = null; PostState(); return; }
        var month = DateTime.Today;
        if (onlyIfChanged && _vacation is not null && _vacation.FilePath == path && _vacation.Month == month.Month && _vacation.Year == month.Year)
        {
            try { if (File.GetLastWriteTime(path) == _vacation.FileLastWrite) return; }
            catch { /* fall through and try a full reload */ }
        }
        _loadingVacation = true;
        try
        {
            _vacation = await Task.Run(() => VacationReader.Load(path, month));
            _vacationError = null;
        }
        catch (Exception ex)
        {
            _vacation = null;
            _vacationError = Friendly(ex).Replace("The schedule file", "The vacation calendar");
            Log.Error($"Vacation: couldn't read {path}", ex);
        }
        finally { _loadingVacation = false; }
        PostState();
        _ = CheckLinksAsync();
    }

    private object? VacationForPage()
    {
        var v = _vacation;
        if (v is null) return null;
        object Box(VacationDay d) => new
        {
            date = d.Date == DateTime.MinValue ? "" : d.Date.ToString("yyyy-MM-dd"),
            row = d.Row, col = d.Column, holiday = d.Holiday, slots = d.SlotRows,
            lines = d.Lines.Select(l => new { row = l.Row, col = l.Column, text = l.Text }),
        };
        return new
        {
            year = v.Year, month = v.Month, sheetName = v.SheetName, fileName = Path.GetFileName(v.FilePath),
            days = v.Days.Select(Box), notes = v.NoteBoxes.Select(Box), sameMonthSheets = v.SameMonthSheets,
            loadedAt = v.LoadedAt.ToString("t"), fileLastWrite = v.FileLastWrite.ToString("g"), lastModifiedBy = v.LastModifiedBy,
        };
    }

    private async Task TestAsync(AppSettings trial)
    {
        try
        {
            var data = await Task.Run(() => ScheduleReader.Load(trial));
            Post(new
            {
                type = "testResult", ok = true,
                message = $"Found {data.Table.Rows.Count} rows on \"{data.SheetName}\"." +
                          (data.JobColumn is null ? " Couldn't spot a job number column, so pick it below." : $" Job numbers are in \"{data.JobColumn}\"."),
                sheets = data.SheetNames,
                columns = data.Table.Columns.Cast<System.Data.DataColumn>().Select(c => c.ColumnName),
            });
        }
        catch (Exception ex)
        {
            Post(new { type = "testResult", ok = false, message = Friendly(ex) });
        }
    }

    // ---------- Data ----------

    private void LoadParts()
    {
        try { _parts = new PartsStore(_settings.EffectiveDataFolder).Load(); }
        catch (Exception ex) { _parts = new(); Post(new { type = "toast", text = "Couldn't read parts: " + ex.Message }); }
        try { _supplies = new SuppliesStore(_settings.EffectiveDataFolder).Load(); }
        catch (Exception ex) { _supplies = new(); Log.Error("Couldn't read the shop supplies list", ex); Post(new { type = "toast", text = "Couldn't read shop supplies: " + ex.Message }); }
        try { _jobTooling = new JobToolingStore(_settings.EffectiveDataFolder).Load(); }
        catch (Exception ex) { _jobTooling = new(); Log.Error("Couldn't read the job tooling list", ex); Post(new { type = "toast", text = "Couldn't read job tooling: " + ex.Message }); }
        PostState();
    }

    /// <summary>
    /// Loads the Davenport catalog that comes with Foreman into the parts list, so nobody has to import it by hand.
    /// It uses Data\davenport-catalog.csv next to Foreman.exe when it's there, otherwise the copy built into the program.
    /// It only adds missing parts and fills blanks, and only runs again when the catalog file changes.
    /// </summary>
    private async Task LoadDavenportCatalogAsync()
    {
        try
        {
            var file = Path.Combine(AppContext.BaseDirectory, "Data", "davenport-catalog.csv");
            string text;
            if (File.Exists(file)) text = await File.ReadAllTextAsync(file);
            else
            {
                using var stream = typeof(MainForm).Assembly.GetManifestResourceStream("Foreman.davenport-catalog.csv")!;
                using var r = new StreamReader(stream);
                text = await r.ReadToEndAsync();
            }
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)))[..16];
            if (hash == _settings.DavenportCatalogHash) return;

            var result = PartsImport.Merge(_parts, new StringReader(text));
            if (result.Added + result.Updated > 0) new PartsStore(_settings.EffectiveDataFolder).Save(_parts);
            _settings.DavenportCatalogHash = hash;
            SettingsStore.Save(_settings);
            Log.Info($"Davenport catalog loaded: {result.Added} added, {result.Updated} filled in");
            PostState();
            if (result.Added > 0) Post(new { type = "toast", text = $"Added {result.Added:N0} Davenport parts from the built-in catalog." });
        }
        catch (Exception ex)
        {
            Log.Error("Couldn't load the Davenport catalog", ex);
        }
    }

    // ---------- Updates ----------

    private Updater.Release? _available;
    private bool _installing;

    private async Task CheckForUpdateAsync(bool quiet)
    {
        if (_installing) return;
        if (!quiet) Post(new { type = "updateStatus", state = "checking", message = "Checking GitHub…" });
        var r = await _updater.CheckAsync();
        _available = r.Newer ? r.Latest : null;
        if (!r.Ok) Log.Info("Update check: " + r.Message);
        Post(new
        {
            type = "updateStatus",
            state = !r.Ok ? (r.NeedsToken ? "needsToken" : "error") : r.Newer ? "available" : "current",
            message = r.Message,
            quiet,
            latest = r.Latest is null ? null : new
            {
                version = AppVersion.Friendly(r.Latest.Version), name = r.Latest.Name, notes = r.Latest.Notes, date = r.Latest.PublishedAt,
                beta = r.Latest.Prerelease, sizeMb = Math.Round(r.Latest.AssetSize / 1048576.0, 1), url = r.Latest.PageUrl,
            },
            checkedAt = DateTime.Now.ToString("t"),
        });
    }

    private async Task InstallUpdateAsync()
    {
        if (_available is null || _installing) return;
        _installing = true;
        try
        {
            var progress = new Progress<int>(p => Post(new { type = "updateStatus", state = "installing", percent = p, message = $"Downloading… {p}%" }));
            await _updater.InstallAsync(_available, progress);
            Post(new { type = "updateStatus", state = "restarting", message = "Installed. Restarting Foreman…" });
            await Task.Delay(600);
            Application.Exit();
        }
        catch (Exception ex)
        {
            Log.Error("Update failed", ex);
            Post(new { type = "updateStatus", state = "error", message = "The update didn't install: " + ex.Message + ". Foreman is unchanged." });
        }
        finally { _installing = false; }
    }

    private async Task ReloadScheduleAsync(bool onlyIfChanged = false)
    {
        if (_loadingSchedule) return;
        var settings = _settings;
        if (string.IsNullOrEmpty(settings.ScheduleFilePath)) { _schedule = null; _scheduleError = null; PostState(); return; }

        if (onlyIfChanged && _schedule is not null && _schedule.FilePath == settings.ScheduleFilePath)
        {
            try { if (File.GetLastWriteTime(settings.ScheduleFilePath) == _schedule.FileLastWrite) return; }
            catch { /* fall through and try a full reload */ }
        }

        _loadingSchedule = true;
        try
        {
            _schedule = await Task.Run(() => ScheduleReader.Load(settings));
            _scheduleError = null;
            var loadedNow = _schedule;
            var own = _skipNextDiff; _skipNextDiff = false;
            try
            {
                if (await Task.Run(() => ActivityLog.Record(loadedNow, own)))
                    Post(new { type = "toast", text = $"The schedule was changed{(string.IsNullOrWhiteSpace(loadedNow.LastModifiedBy) ? "" : " by " + loadedNow.LastModifiedBy)}. See Recent changes on Home." });
            }
            catch (Exception ex) { Log.Warn("Recent changes: couldn't compare the schedule: " + ex.Message); }
        }
        catch (Exception ex)
        {
            _scheduleError = Friendly(ex);
            Log.Error($"Schedule: couldn't read {settings.ScheduleFilePath}", ex);
        }
        finally
        {
            _loadingSchedule = false;
        }
        PostState();
        _ = CheckLinksAsync();
    }

    /// <summary>Reads the PO list out of EstiTrack and sends it to the page. EstiTrack's files are only read, never changed.</summary>
    /// <summary>True once someone asked for every PO; otherwise the list holds the past month.</summary>
    private bool _posAll;

    private async Task LoadPosAsync()
    {
        var s = _settings;
        if (string.IsNullOrWhiteSpace(s.EstiTrackFolder)) { Post(new { type = "pos", notSet = true }); return; }
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var list = await Task.Run(() => _esti.Load(s.EstiTrackFolder, s.PoTable, s.PoLineTable, _posAll ? 0 : 31));
            Log.Info($"EstiTrack: read {list.Total:N0} POs from {list.HeaderTable} (lines: {(list.LineTable.Length > 0 ? list.LineTable : "none")}) in {sw.Elapsed.TotalSeconds:0.0}s");
            Post(new { type = "pos", list.Folder, list.HeaderTable, list.LineTable, list.PoField, list.Columns, list.Rows, list.Records, list.ItemText, list.Total, list.Days, list.ReadAt });
        }
        catch (Exception ex)
        {
            if (ex is not EstiTrackException) Log.Error("EstiTrack: couldn't read the POs", ex);
            Post(new { type = "pos", error = ex is EstiTrackException ? ex.Message : Friendly(ex), pick = ex is EstiTrackException && ex.Message.Contains("Pick it") });
        }
    }

    private static string Friendly(Exception ex) => ex switch
    {
        IOException io when io.HResult == unchecked((int)0x80070020) => "The schedule file is busy right now. Try again in a moment.",
        UnauthorizedAccessException => "Windows says you don't have permission to read that file.",
        ExcelDataReader.Exceptions.HeaderException => "That file doesn't look like an Excel workbook.",
        _ => ex.Message,
    };

    // Watches the schedule's folder so a save by someone else shows up in Foreman within a couple of seconds.
    // Watching doesn't open or lock the file.
    private FileSystemWatcher? _watcher;
    private readonly System.Windows.Forms.Timer _watchDebounce = new() { Interval = 2000 };
    private void ConfigureWatcher()
    {
        _watcher?.Dispose(); _watcher = null;
        var path = _settings.ScheduleFilePath;
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
            _watcher = new FileSystemWatcher(dir, Path.GetFileName(path))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
                SynchronizingObject = this,
            };
            FileSystemEventHandler kick = (_, _) => { _watchDebounce.Stop(); _watchDebounce.Start(); };
            _watcher.Changed += kick; _watcher.Created += kick; _watcher.Renamed += (o, e) => kick(o, e);
            _watcher.Error += (_, e) => Log.Warn("Schedule: folder watch stopped: " + e.GetException().Message);
            _watcher.EnableRaisingEvents = true;
        }
        catch (Exception ex) { Log.Warn("Schedule: can't watch the folder, using the refresh timer only: " + ex.Message); }
    }

    private void ConfigureTimer()
    {
        ConfigureWatcher();
        _autoRefresh.Stop();
        if (_settings.AutoRefreshMinutes > 0)
        {
            _autoRefresh.Interval = _settings.AutoRefreshMinutes * 60_000;
            _autoRefresh.Start();
        }
    }

    // ---------- Talking to the page ----------

    // ---------- Shop connection (the dot at the bottom of the sidebar) ----------

    private sealed record Link(string Name, bool Ok, string Problem);
    private List<Link> _links = new();
    private bool _checkingLinks;

    /// <summary>
    /// Checks every shared file and folder set in Configuration. Runs off the UI thread because a network share
    /// that's down can take several seconds to answer. The sidebar dot is green when all are fine, orange for one
    /// problem and red for two or more.
    /// </summary>
    private async Task CheckLinksAsync()
    {
        if (_checkingLinks) return;
        _checkingLinks = true;
        try
        {
            var s = _settings;
            string? scheduleError = _scheduleError, vacationError = _vacationError;
            var links = await Task.Run(() =>
            {
                bool FileOk(string p) { try { return File.Exists(p); } catch { return false; } }
                bool DirOk(string p) { try { return Directory.Exists(p); } catch { return false; } }
                var list = new List<Link>
                {
                    string.IsNullOrWhiteSpace(s.ScheduleFilePath) ? new("Shop schedule", false, "not set")
                        : scheduleError is not null || !FileOk(s.ScheduleFilePath) ? new("Shop schedule", false, "can't be read") : new("Shop schedule", true, ""),
                    string.IsNullOrWhiteSpace(s.VacationFile) ? new("Vacation calendar", false, "not set")
                        : vacationError is not null || !FileOk(s.VacationFile.Trim()) ? new("Vacation calendar", false, "can't be read") : new("Vacation calendar", true, ""),
                    string.IsNullOrWhiteSpace(s.JobFolder) ? new("Job prints and layouts", false, "not set")
                        : !DirOk(s.JobFolder.Trim()) ? new("Job prints and layouts", false, "folder not found") : new("Job prints and layouts", true, ""),
                    string.IsNullOrWhiteSpace(s.LayoutTemplate) ? new("Blank layout", false, "not set")
                        : !FileOk(s.LayoutTemplate.Trim()) ? new("Blank layout", false, "file not found") : new("Blank layout", true, ""),
                };
                if (!string.IsNullOrWhiteSpace(s.EstiTrackFolder))
                    list.Add(DirOk(s.EstiTrackFolder.Trim()) ? new("EstiTrack data", true, "") : new("EstiTrack data", false, "folder not found"));
                // Foreman's own lists are optional: blank means this PC. Only a folder that's set and missing is a problem.
                if (!string.IsNullOrWhiteSpace(s.DataFolder))
                    list.Add(DirOk(s.DataFolder.Trim()) ? new("Foreman's own lists", true, "") : new("Foreman's own lists", false, "folder not found"));
                return list;
            });
            var changed = !links.SequenceEqual(_links);
            _links = links;
            if (changed) PostState();
        }
        finally { _checkingLinks = false; }
    }

    // Many things finish at once while Foreman starts (parts, schedule, vacation calendar, shared file checks), and each
    // used to send the whole state and redraw the page. Now they're gathered and sent once, a moment later.
    private bool _statePending, _stateFirstRun;

    private void PostState(bool firstRun = false)
    {
        _stateFirstRun |= firstRun;
        if (_statePending || _web.CoreWebView2 is null) return;
        _statePending = true;
        _ = Task.Delay(40).ContinueWith(_ =>
        {
            try
            {
                if (IsDisposed) return;
                BeginInvoke(() =>
                {
                    _statePending = false;
                    var fr = _stateFirstRun; _stateFirstRun = false;
                    SendState(fr);
                });
            }
            catch (InvalidOperationException) { /* closing */ }
        }, TaskScheduler.Default);
    }

    private void SendState(bool firstRun)
    {
        object? schedule = _schedule is null ? null : new
        {
            columns = _schedule.Table.Columns.Cast<System.Data.DataColumn>().Select(c => c.ColumnName),
            rows = _schedule.Table.Rows.Cast<System.Data.DataRow>().Select(r => r.ItemArray.Select(v => v as string ?? "")),
            rowNumbers = _schedule.RowNumbers,
            looks = _schedule.Looks is null ? null : _schedule.RowNumbers.Select(rn => Enumerable.Range(0, _schedule.Table.Columns.Count).Select(c => LookForPage(_schedule.Looks.Get(rn, c)))),
            headerLooks = _schedule.Looks is null ? null : Enumerable.Range(0, _schedule.Table.Columns.Count).Select(c => LookForPage(_schedule.Looks.Get(_schedule.HeaderRow, c))),
            colorKey = _schedule.Key.Select(k => new { text = k.Text, fill = k.Fill, col = k.Column, color = k.Color, title = k.Title }),
            footer = _schedule.Footer.Select(f => new { text = f.Text, fill = f.Fill, color = f.Color, bold = f.Bold }),
            editable = ScheduleWriter.CanEdit(_schedule.FilePath),
            sheetNames = _schedule.SheetNames,
            sheetName = _schedule.SheetName,
            fileName = Path.GetFileName(_schedule.FilePath),
            fileLastWrite = _schedule.FileLastWrite.ToString("g"),
            loadedAt = _schedule.LoadedAt.ToString("t"),
            jobColumn = _schedule.JobColumn,
            partColumn = _schedule.PartColumn,
        };
        Post(new
        {
            type = "state",
            firstRun,
            settings = _settings,
            parts = _parts,
            supplies = _supplies,
            jobTooling = _jobTooling,
            schedule,
            scheduleError = _scheduleError,
            scheduleLoading = _loadingSchedule && _schedule is null,
            vacation = VacationForPage(),
            links = _links.Select(l => new { name = l.Name, ok = l.Ok, problem = l.Problem }),
            vacationError = _vacationError,
            defaultDataFolder = SettingsStore.DefaultFolder,
            recent = RecentForPage(),
            imageBase = $"https://{ImageHost}/",
            version = AppVersion.Display,
            activity = ActivityLog.Load().Take(20).Select(a => new { when = RecentFiles.When(a.When), a.Who, a.File, a.Changes }),
            hasUpdateToken = Updater.HasToken,
        });
    }

    private static IEnumerable<object> RecentForPage() =>
        RecentFiles.Load().Select(r => new { r.Name, r.Where, r.IsFolder, r.Path, openedAt = RecentFiles.When(r.OpenedAt) });

    private static object? LookForPage(CellLook? l) => l is null ? null : new { f = l.Fill, c = l.Color, b = l.Bold };

    /// <summary>The page sends where the web panel goes, in screen pixels inside the window.</summary>
    private static Rectangle ReadRect(JsonNode? r) => r is null ? Rectangle.Empty : new Rectangle(
        (int)Math.Round((double?)r["x"] ?? 0), (int)Math.Round((double?)r["y"] ?? 0),
        Math.Max(0, (int)Math.Round((double?)r["w"] ?? 0)), Math.Max(0, (int)Math.Round((double?)r["h"] ?? 0)));

    private void Post(object message)
    {
        if (_web.CoreWebView2 is null) return;
        _web.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(message, Web));
    }

    // ---------- Windows bits ----------

    private string? PickFolder(string title, string? current)
    {
        using var dlg = new FolderBrowserDialog { Description = title, UseDescriptionForTitle = true, ShowNewFolderButton = false };
        if (!string.IsNullOrWhiteSpace(current) && Directory.Exists(current)) dlg.InitialDirectory = current;
        return dlg.ShowDialog(this) == DialogResult.OK ? dlg.SelectedPath : null;
    }

    private async Task FetchDavenportPictureAsync(string partNo)
    {
        partNo = partNo.Trim();
        Log.Info($"Picture: looking up {partNo} on Davenport's portal");
        (byte[] Bytes, string Ext)? pic = null;
        Exception? firstError = null;
        try
        {
            pic = await _davenport.FetchAsync(partNo);
        }
        catch (Exception ex)
        {
            firstError = ex;
            Log.Warn($"Picture: direct download failed for {partNo}, trying through the browser instead: {Log.Describe(ex)}");
        }

        if (firstError is not null && _browserFetcher is not null)
        {
            try
            {
                pic = await _browserFetcher.FetchAsync(partNo);
                firstError = null;
            }
            catch (Exception ex)
            {
                Log.Error($"Picture: browser download failed for {partNo}", ex);
                Post(new { type = "pictureNotFound", part = partNo, error = "Couldn't get the picture from Davenport's site. Details are in Configuration > Log." });
                return;
            }
        }
        else if (firstError is not null)
        {
            Log.Error($"Picture: download failed for {partNo}", firstError);
        }

        if (pic is { } found)
        {
            var saved = SavePicture(found.Bytes, found.Ext, partNo);
            Log.Info($"Picture: saved {partNo} ({found.Bytes.Length:N0} bytes)");
            KeepDavenportPicture(partNo, saved);
        }
        else
        {
            Log.Info($"Picture: Davenport's portal has no picture for {partNo}");
            Post(new { type = "pictureNotFound", part = partNo });
        }
    }

    /// <summary>
    /// A catalog pack is a .zip with a CSV (Part #, Description, Price, Picture) and the pictures it names.
    /// </summary>
    private async Task ImportPackAsync(string zipPath)
    {
        try
        {
            var imagesDir = Path.Combine(_settings.EffectiveDataFolder, "images");
            Directory.CreateDirectory(imagesDir);
            var parts = _parts;
            var result = await Task.Run(() =>
            {
                using var zip = System.IO.Compression.ZipFile.OpenRead(zipPath);
                var csvEntry = zip.Entries.FirstOrDefault(e => e.FullName.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidDataException("That zip has no CSV parts list in it.");
                var byName = zip.Entries.Where(e => e.Length > 0)
                    .GroupBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

                string? Save(string file)
                {
                    if (!byName.TryGetValue(Path.GetFileName(file), out var entry)) return null;
                    var ext = Path.GetExtension(entry.Name).ToLowerInvariant();
                    if (!PictureTypes.Contains(ext)) return null;
                    var name = Guid.NewGuid().ToString("N")[..12] + ext;
                    entry.ExtractToFile(Path.Combine(imagesDir, name));
                    return "images/" + name;
                }

                using var reader = new StreamReader(csvEntry.Open());
                return PartsImport.Merge(parts, reader, Save);
            });
            new PartsStore(_settings.EffectiveDataFolder).Save(_parts);
            Log.Info($"Import from {Path.GetFileName(zipPath)}: {result.Added} added, {result.Updated} filled in, {result.Skipped} skipped");
            PostState();
            Post(new { type = "toast", text = $"Imported {Path.GetFileName(zipPath)}: {result.Added:N0} added, {result.Updated:N0} filled in." });
        }
        catch (Exception ex)
        {
            Log.Error($"Import of {zipPath} failed", ex);
            Post(new { type = "toast", text = "Couldn't import that pack. Details are in Configuration > Log." });
        }
    }

    private void ImportParts(TextReader reader, string source)
    {
        var result = PartsImport.Merge(_parts, reader);
        Log.Info($"Import from {source}: {result.Added} added, {result.Updated} filled in, {result.Skipped} skipped");
        new PartsStore(_settings.EffectiveDataFolder).Save(_parts);
        PostState();
        Post(new { type = "toast", text = $"Imported {source}: {result.Added:N0} added, {result.Updated:N0} filled in, {result.Skipped:N0} already there." });
    }

    private static readonly string[] PictureTypes = { ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp" };
    private const long MaxPictureBytes = 25 * 1024 * 1024;

    private void ChoosePicture()
    {
        using var dlg = new OpenFileDialog
        {
            Title = "Choose a picture of the part",
            Filter = "Pictures|*.jpg;*.jpeg;*.png;*.gif;*.bmp;*.webp|All files|*.*",
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        var ext = Path.GetExtension(dlg.FileName).ToLowerInvariant();
        if (!PictureTypes.Contains(ext)) { Post(new { type = "toast", text = "That isn't a picture file." }); return; }
        if (new FileInfo(dlg.FileName).Length > MaxPictureBytes) { Post(new { type = "toast", text = "That picture is too big (over 25 MB)." }); return; }
        SavePicture(File.ReadAllBytes(dlg.FileName), ext);
    }

    private void PastePicture(string dataUrl)
    {
        // data:image/png;base64,....
        var comma = dataUrl.IndexOf(',');
        if (!dataUrl.StartsWith("data:image/") || comma < 0) return;
        var mime = dataUrl[11..dataUrl.IndexOf(';')];
        var ext = mime switch { "jpeg" => ".jpg", "png" => ".png", "gif" => ".gif", "bmp" => ".bmp", "webp" => ".webp", _ => ".png" };
        var bytes = Convert.FromBase64String(dataUrl[(comma + 1)..]);
        if (bytes.Length > MaxPictureBytes) { Post(new { type = "toast", text = "That picture is too big." }); return; }
        SavePicture(bytes, ext);
    }

    /// <summary>Copies the picture into the data folder's images folder, so it travels with the parts list.</summary>
    private string SavePicture(byte[] bytes, string ext, string? fromDavenport = null)
    {
        var dir = Path.Combine(_settings.EffectiveDataFolder, "images");
        Directory.CreateDirectory(dir);
        var name = Guid.NewGuid().ToString("N")[..12] + ext;
        File.WriteAllBytes(Path.Combine(dir, name), bytes);
        Post(new { type = "pictureSaved", picture = "images/" + name, fromDavenport });
        return "images/" + name;
    }

    /// <summary>
    /// A picture fetched from Davenport goes straight onto the part in the parts list, so it is kept
    /// without pressing Save. Only fills a part that has no picture yet; a picture someone chose stays.
    /// </summary>
    private void KeepDavenportPicture(string partNo, string picture)
    {
        var part = _parts.FirstOrDefault(p => string.Equals(p.PartNumber.Trim(), partNo, StringComparison.OrdinalIgnoreCase));
        if (part is null || !string.IsNullOrWhiteSpace(part.Picture)) return;
        part.Picture = picture;
        try
        {
            new PartsStore(_settings.EffectiveDataFolder).Save(_parts);
            Post(new { type = "partPictureKept", part = part.PartNumber, picture });
        }
        catch (Exception ex)
        {
            part.Picture = "";
            Log.Error($"Picture: couldn't save {partNo} to the parts list", ex);
        }
    }

    /// <summary>Downloads a product picture from the page open in Foreman's browser into the images folder. Null if it couldn't.</summary>
    private async Task<string?> KeepWebPictureAsync(string imageUrl)
    {
        if (await WebSearchPanel.DownloadPictureAsync(imageUrl, _webSearch?.CurrentUrl) is not { } got) return null;
        return await KeepImageAsync(got.Bytes, got.Ext);
    }

    /// <summary>Saves a picture in the data folder's images folder and returns its path for the lists.</summary>
    private async Task<string> KeepImageAsync(byte[] bytes, string ext)
    {
        var dir = Path.Combine(_settings.EffectiveDataFolder, "images");
        Directory.CreateDirectory(dir);
        var name = Guid.NewGuid().ToString("N")[..12] + ext;
        await File.WriteAllBytesAsync(Path.Combine(dir, name), bytes);
        return "images/" + name;
    }

    /// <summary>
    /// Gives every MSC item in Shop Supplies and Job Tooling that has an MSC # but no picture the picture from its MSC
    /// product page, one at a time in the background. Items added from an EstiTrack PO also get MSC's product title
    /// in place of the PO's description. Each MSC # is tried once per run of Foreman.
    /// </summary>
    private async Task FillMscPicturesAsync()
    {
        if (_mscPictures is null || _fillingMsc) return;
        _fillingMsc = true;
        int pics = 0, titles = 0, missed = 0;
        try
        {
            while (NextMscLookup() is { } num)
            {
                _mscTried.Add(num);
                Log.Info($"MSC lookup: {num}");
                var got = await _mscPictures.FetchAsync(num);
                if (got is null) { missed++; continue; }
                var pic = got.Bytes is { } bytes ? await KeepImageAsync(bytes, got.Ext) : null;
                // The lists may have been saved while MSC was answering, so look the item up again in the current ones.
                bool suppliesChanged = false, toolsChanged = false;
                foreach (var x in _supplies.Where(x => MscPictureFetcher.MscNumber(x.PartNumber) == num))
                {
                    if (pic is not null && string.IsNullOrEmpty(x.Picture)) { x.Picture = pic; pics++; suppliesChanged = true; }
                    if (NeedsMscTitle(x) && got.Name != "") { x.Name = got.Name; x.FromPo = false; titles++; suppliesChanged = true; }
                }
                foreach (var j in _jobTooling)
                    foreach (var t in j.Tools.Where(t => MscPictureFetcher.MscNumber(t.PartNumber) == num))
                    {
                        if (pic is not null && string.IsNullOrEmpty(t.Picture)) { t.Picture = pic; pics++; toolsChanged = true; }
                        if (NeedsMscTitle(t, j.Job) && got.Name != "") { t.Name = got.Name; t.FromPo = false; titles++; toolsChanged = true; }
                    }
                if (suppliesChanged) new SuppliesStore(_settings.EffectiveDataFolder).Save(_supplies);
                if (toolsChanged) new JobToolingStore(_settings.EffectiveDataFolder).Save(_jobTooling);
                if (suppliesChanged || toolsChanged) { Log.Info($"MSC lookup: saved {num}"); PostState(); }
            }
            if (titles + pics > 0)
                Post(new { type = "toast", text = $"Got {(titles > 0 ? $"{titles} title{(titles == 1 ? "" : "s")}" : "")}{(titles > 0 && pics > 0 ? " and " : "")}{(pics > 0 ? $"{pics} picture{(pics == 1 ? "" : "s")}" : "")} from MSC" });
            else if (missed > 0)
                Post(new { type = "toast", text = $"MSC's site didn't answer for {missed} item{(missed == 1 ? "" : "s")}. Foreman tries again next time it starts." });
        }
        catch (Exception ex) { Log.Error("MSC lookup stopped", ex); }
        finally { _fillingMsc = false; }
    }

    /// <summary>
    /// True when an item's name is still the description from the PO it was added from. Items added before Foreman
    /// marked them are spotted by a job tool whose name starts with its job number ("#2676 #5 PTD drill") or a supply
    /// whose notes are only the PO number.
    /// </summary>
    private static bool NeedsMscTitle(Supply x) =>
        x.FromPo || (string.IsNullOrEmpty(x.Picture) && System.Text.RegularExpressions.Regex.IsMatch(x.Notes.Trim(), @"^PO\s+\S+$"));
    private static bool NeedsMscTitle(JobTool t, string job) =>
        t.FromPo || (job.Trim().Length > 0 && System.Text.RegularExpressions.Regex.IsMatch(t.Name, $@"^\s*#?{System.Text.RegularExpressions.Regex.Escape(job.Trim())}\b"));

    private string? NextMscLookup()
    {
        var items = _supplies.Select(x => (Want: string.IsNullOrEmpty(x.Picture) || NeedsMscTitle(x), x.PartNumber, x.Website, x.Url))
            .Concat(_jobTooling.SelectMany(j => j.Tools.Select(t => (Want: string.IsNullOrEmpty(t.Picture) || NeedsMscTitle(t, j.Job), t.PartNumber, t.Website, t.Url))));
        foreach (var (want, partNumber, website, url) in items)
        {
            if (!want || !MscPictureFetcher.IsMsc(website, url)) continue;
            if (MscPictureFetcher.MscNumber(partNumber) is { } num && !_mscTried.Contains(num)) return num;
        }
        return null;
    }

    /// <summary>Keeps a website tile's logo in the data folder (images\sites) and tells the page.</summary>
    private void SaveSiteLogo(string tileUrl, byte[] bytes, string ext, bool auto)
    {
        try
        {
            var dir = Path.Combine(_settings.EffectiveDataFolder, "images", "sites");
            Directory.CreateDirectory(dir);
            string host;
            try { host = new Uri(tileUrl).Host.Replace("www.", ""); } catch { host = "site"; }
            var name = string.Concat(host.Select(c => char.IsLetterOrDigit(c) || c is '.' or '-' ? c : '-')) + "-" + Guid.NewGuid().ToString("N")[..6] + ext;
            File.WriteAllBytes(Path.Combine(dir, name), bytes);
            Log.Info($"Site logo for {host} saved ({(auto ? "from the site" : "chosen by hand")}, {bytes.Length:N0} bytes)");
            Post(new { type = "siteLogo", url = tileUrl, logo = "images/sites/" + name, auto });
        }
        catch (Exception ex) { Log.Error("Couldn't save the site logo", ex); }
    }

    private const string ImageHost = "foreman-data.example";

    private void MapDataFolder()
    {
        if (_web.CoreWebView2 is null) return;
        Directory.CreateDirectory(_settings.EffectiveDataFolder);
        _web.CoreWebView2.ClearVirtualHostNameToFolderMapping(ImageHost);
        _web.CoreWebView2.SetVirtualHostNameToFolderMapping(ImageHost, _settings.EffectiveDataFolder, CoreWebView2HostResourceAccessKind.Allow);
    }

    /// <summary>Opens a read-only temporary copy, so nothing typed in Excel can be saved over the shop's file.</summary>
    /// <summary>
    /// Prints the schedule the way Excel prints it: a read-only copy opens in Excel on the schedule's sheet, straight
    /// to Excel's own Print screen (printer, copies, preview). The shop's file itself is never opened.
    /// </summary>
    private void PrintScheduleInExcel()
    {
        var path = _settings.ScheduleFilePath;
        if (!File.Exists(path)) { Post(new { type = "toast", text = "Can't find the schedule file." }); return; }
        string copy;
        try
        {
            copy = Path.Combine(Path.GetTempPath(), $"Foreman - schedule to print {DateTime.Now:HHmmss}" + Path.GetExtension(path));
            using (var src = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var dst = new FileStream(copy, FileMode.Create, FileAccess.Write))
                src.CopyTo(dst);
        }
        catch (Exception ex) { Log.Error("Print: couldn't copy the schedule", ex); Post(new { type = "toast", text = "Couldn't read the schedule to print it: " + Friendly(ex) }); return; }

        var sheet = _schedule?.SheetName ?? "";
        Post(new { type = "toast", text = "Opening Excel's Print screen…" });
        // Excel is driven from its own thread so Foreman doesn't freeze while Excel starts.
        var thread = new Thread(() =>
        {
            try
            {
                var type = Type.GetTypeFromProgID("Excel.Application") ?? throw new InvalidOperationException("Excel isn't installed on this PC.");
                dynamic xl = Activator.CreateInstance(type)!;
                xl.Visible = true;
                dynamic wb = xl.Workbooks.Open(copy, 0, true); // don't update links, read-only
                if (sheet.Length > 0) { try { wb.Worksheets[sheet].Activate(); } catch { } }
                try { xl.WindowState = -4137; } catch { } // maximized
                try { Native.SetForegroundWindow(new IntPtr((long)xl.Hwnd)); } catch { }
                Thread.Sleep(400);
                try { xl.CommandBars.ExecuteMso("PrintPreviewAndPrint"); }
                catch { BeginInvoke(() => Post(new { type = "toast", text = "The schedule is open in Excel. Press Ctrl+P to print." })); }
                Log.Info("Print: schedule opened in Excel's Print screen");
            }
            catch (Exception ex)
            {
                Log.Error("Print: couldn't drive Excel, using Windows' print command instead", ex);
                try
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(copy) { UseShellExecute = true, Verb = "print" });
                    BeginInvoke(() => Post(new { type = "toast", text = "Sent the schedule to the default printer through Excel." }));
                }
                catch (Exception ex2)
                {
                    Log.Error("Print failed", ex2);
                    BeginInvoke(() => Post(new { type = "toast", text = "Couldn't print: " + ex2.Message }));
                }
            }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    /// <summary>The schedule row for a job number, for filling in a new layout: what rod it runs on.</summary>
    private Dictionary<string, string> ScheduleRowFor(string job)
    {
        var found = new Dictionary<string, string>();
        var sc = _schedule;
        if (sc is null || job.Length == 0) return found;
        var cols = sc.Table.Columns.Cast<System.Data.DataColumn>().Select(c => c.ColumnName).ToList();
        foreach (System.Data.DataRow r in sc.Table.Rows)
        {
            var cells = r.ItemArray.Select(v => v as string ?? "").ToList();
            int at = cells.FindIndex(v => string.Equals(v.Trim(), job, StringComparison.OrdinalIgnoreCase));
            if (at < 0) continue;
            // The material column sits next to the job (RUNNING, then the rod in the unnamed column after DOWN REASON).
            var rodCol = cols.FindIndex(c => c.Contains("rod", StringComparison.OrdinalIgnoreCase) && !c.Contains("next", StringComparison.OrdinalIgnoreCase));
            if (rodCol < 0) rodCol = cols.FindIndex(c => c.StartsWith("Column ", StringComparison.Ordinal) && cells[cols.IndexOf(c)].Contains('/'));
            if (rodCol >= 0 && cells[rodCol].Length > 0) found["rod"] = cells[rodCol];
            break;
        }
        return found;
    }

    private void OpenScheduleCopy()
    {
        var path = _settings.ScheduleFilePath;
        if (!File.Exists(path)) { Post(new { type = "toast", text = "Can't find the schedule file." }); return; }
        var copy = Path.Combine(Path.GetTempPath(), "Foreman - schedule copy (read-only)" + Path.GetExtension(path));
        if (File.Exists(copy)) File.SetAttributes(copy, FileAttributes.Normal);
        using (var src = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var dst = new FileStream(copy, FileMode.Create, FileAccess.Write))
            src.CopyTo(dst);
        File.SetAttributes(copy, FileAttributes.ReadOnly);
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(copy) { UseShellExecute = true });
    }
}
