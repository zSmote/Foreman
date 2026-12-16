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
    private ProductPreview? _preview;
    private readonly FileServer _files = new();
    // Loaded in the background as Foreman starts; searches wait for it only if they come in the first moment.
    private readonly Task<MscCatalog> _catalog = Task.Run(MscCatalog.LoadEmbedded);
    private WebSearchPanel? _webSearch;

    private AppSettings _settings = SettingsStore.Load();
    private List<Part> _parts = new();
    private List<Tool> _tools = new();
    private ScheduleData? _schedule;
    private string? _scheduleError;
    private bool _loadingSchedule;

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

        _autoRefresh.Tick += async (_, _) => await ReloadScheduleAsync(onlyIfChanged: true);
        _updateTimer.Tick += async (_, _) => await CheckForUpdateAsync(quiet: true);
    }

    /// <summary>Starts loading while the window is still hidden behind the boot screen.</summary>
    public void Begin()
    {
        _ = Handle;
        _ = _web.Handle; // WebView2 can start before the window is shown
        _ = StartAsync();
    }

    private void Status(string text) => _splash?.SetStatus(text);

    private async void RaiseReady()
    {
        if (_readyRaised) return;
        _readyRaised = true;
        await Task.Delay(150); // let the page draw
        Ready?.Invoke();
    }

    private async Task StartAsync()
    {
        try
        {
            Status("Starting up…");
            var dataDir = Path.Combine(SettingsStore.MoveOldFolder(Environment.SpecialFolder.LocalApplicationData), "WebView2");
            var env = await CoreWebView2Environment.CreateAsync(null, dataDir);
            await _web.EnsureCoreWebView2Async(env);
            _browserFetcher = new BrowserFetcher(this, env);
            _preview = new ProductPreview(this, env);
            _webSearch = new WebSearchPanel(this, env, Post);
            Log.Info($"Foreman {AppVersion.Current} started on {Environment.OSVersion}, WebView2 {env.BrowserVersionString}");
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

        using var stream = typeof(MainForm).Assembly.GetManifestResourceStream("Foreman.index.html")!;
        using var reader = new StreamReader(stream);
        core.NavigateToString(await reader.ReadToEndAsync());

        Status("Loading your parts and tooling…");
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
                    // Show the window once the schedule is in, or after a few seconds if the share is slow.
                    await Task.WhenAny(ReloadScheduleAsync(), Task.Delay(6000));
                }
                RaiseReady();
                if (_settings.AutoUpdate) _ = Task.Delay(4000).ContinueWith(_ => BeginInvoke(async () => await CheckForUpdateAsync(quiet: true)));
                break;

            case "reloadSchedule":
                await ReloadScheduleAsync();
                break;

            case "saveTools":
                _tools = m["tools"].Deserialize<List<Tool>>(Web) ?? new();
                new ToolsStore(_settings.EffectiveDataFolder).Save(_tools);
                PostState();
                if ((string?)m["toast"] is { Length: > 0 } toolToast) Post(new { type = "toast", text = toolToast });
                break;

            case "copyText":
                Clipboard.SetText((string?)m["text"] is { Length: > 0 } copyText ? copyText : " ");
                Post(new { type = "toast", text = (string?)m["toast"] ?? "Copied" });
                break;

            case "saveParts":
                _parts = m["parts"].Deserialize<List<Part>>(Web) ?? new();
                new PartsStore(_settings.EffectiveDataFolder).Save(_parts);
                PostState();
                Post(new { type = "toast", text = "Saved" });
                break;

            case "saveSettings":
                var newSettings = m["settings"].Deserialize<AppSettings>(Web) ?? new();
                newSettings.KeepInternal(_settings);
                var dataMoved = !string.Equals(newSettings.EffectiveDataFolder, _settings.EffectiveDataFolder, StringComparison.OrdinalIgnoreCase);
                SettingsStore.Save(newSettings);
                _settings = newSettings;
                if (dataMoved) { MapDataFolder(); LoadParts(); }
                ConfigureTimer();
                await ReloadScheduleAsync();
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
                        items = found.Select(f => new { f.Name, f.Where, f.IsFolder, f.Path, modified = f.Modified.ToString("g") }),
                    });
                }
                catch (Exception ex)
                {
                    Log.Error($"Prints and layouts: search for {query} failed", ex);
                    Post(new { type = "jobFiles", query, items = Array.Empty<object>(), error = Friendly(ex) });
                }
                break;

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

            case "catSearch":
            {
                // One search of the MSC list. It runs off the window's thread, so the window never waits on it.
                var catalog = await _catalog;
                var filters = new Dictionary<string, HashSet<string>>();
                if (m["filters"] is JsonObject fo)
                    foreach (var (k, v) in fo)
                        if (v is JsonArray arr) filters[k] = arr.Select(x => (string?)x ?? "").ToHashSet();
                var q = (string?)m["q"] ?? "";
                var kind = (string?)m["kind"] ?? "";
                var limit = (int?)m["limit"] ?? 25;
                try
                {
                    var result = await Task.Run(() => catalog.Search(q, kind, filters, limit));
                    Post(new { type = "catResults", key = (string?)m["key"], total = result.Total, rows = result.Rows, counts = result.Counts });
                }
                catch (Exception ex)
                {
                    Log.Error($"MSC catalog: search for \"{q}\" failed", ex);
                    Post(new { type = "catResults", key = (string?)m["key"], total = 0, rows = Array.Empty<object>(), counts = new Dictionary<string, object>() });
                }
                break;
            }

            case "importTools":
                // (A catalog-sized import still works; Tooling offers to trim it, and only draws 200 rows at a time.)
            {
                using var dlg = new OpenFileDialog { Title = "Choose a list of drill bits and taps", Filter = "CSV lists|*.csv;*.txt|All files|*.*" };
                if (dlg.ShowDialog(this) != DialogResult.OK) break;
                try
                {
                    using var reader = new StreamReader(dlg.FileName);
                    var result = ToolsImport.Merge(_tools, reader);
                    new ToolsStore(_settings.EffectiveDataFolder).Save(_tools);
                    Log.Info($"Tooling: imported {Path.GetFileName(dlg.FileName)}: {result.Added} added, {result.Updated} filled in, {result.Skipped} skipped");
                    PostState();
                    Post(new { type = "toast", text = $"Imported {result.Added:N0} new item(s), filled in {result.Updated:N0}." });
                }
                catch (Exception ex)
                {
                    Log.Error($"Tooling: import of {dlg.FileName} failed", ex);
                    Post(new { type = "toast", text = "Couldn't import that file: " + ex.Message });
                }
                break;
            }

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
                var webQuery = ((string?)m["query"] ?? "").Trim();
                var url = webQuery.Length > 0 ? WebSearchPanel.SearchUrl(webQuery) : (string?)m["url"];
                if (_webSearch is not null) await _webSearch.ShowAsync(url, ReadRect(m["rect"]));
                break;
            }
            case "mscPreview":
            {
                var item = ((string?)m["item"] ?? "").Trim();
                if (item.Length == 0 || _preview is null) break;
                var result = await _preview.LoadAsync(item);
                result["type"] = "mscPreview";
                result["item"] = item;
                Post(result);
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

            case "openBackups":
                Directory.CreateDirectory(ScheduleWriter.BackupFolder);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(ScheduleWriter.BackupFolder) { UseShellExecute = true });
                break;

            case "openScheduleCopy":
                OpenScheduleCopy();
                break;
        }
    }

    private async Task SaveScheduleAsync(JsonObject m)
    {
        var loaded = _schedule;
        if (loaded is null) { Post(new { type = "scheduleSaveFailed", message = "The schedule isn't loaded." }); return; }
        var edits = (m["edits"]?.AsArray() ?? new JsonArray())
            .Select(e => new CellEdit((int)e!["row"]!, (int)e["column"]!, (string?)e["old"] ?? "", (string?)e["new"] ?? "", (string?)e["fill"]))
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
        _tools = new ToolsStore(_settings.EffectiveDataFolder).Load();
        try { _parts = new PartsStore(_settings.EffectiveDataFolder).Load(); }
        catch (Exception ex) { _parts = new(); Post(new { type = "toast", text = "Couldn't read parts: " + ex.Message }); }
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
    }

    private static string Friendly(Exception ex) => ex switch
    {
        IOException io when io.HResult == unchecked((int)0x80070020) => "The schedule file is busy right now. Try again in a moment.",
        UnauthorizedAccessException => "Windows says you don't have permission to read that file.",
        ExcelDataReader.Exceptions.HeaderException => "That file doesn't look like an Excel workbook.",
        _ => ex.Message,
    };

    private void ConfigureTimer()
    {
        _autoRefresh.Stop();
        if (_settings.AutoRefreshMinutes > 0)
        {
            _autoRefresh.Interval = _settings.AutoRefreshMinutes * 60_000;
            _autoRefresh.Start();
        }
    }

    // ---------- Talking to the page ----------

    private void PostState(bool firstRun = false)
    {
        object? schedule = _schedule is null ? null : new
        {
            columns = _schedule.Table.Columns.Cast<System.Data.DataColumn>().Select(c => c.ColumnName),
            rows = _schedule.Table.Rows.Cast<System.Data.DataRow>().Select(r => r.ItemArray.Select(v => v as string ?? "")),
            rowNumbers = _schedule.RowNumbers,
            looks = _schedule.Looks is null ? null : _schedule.RowNumbers.Select(rn => Enumerable.Range(0, _schedule.Table.Columns.Count).Select(c => LookForPage(_schedule.Looks.Get(rn, c)))),
            headerLooks = _schedule.Looks is null ? null : Enumerable.Range(0, _schedule.Table.Columns.Count).Select(c => LookForPage(_schedule.Looks.Get(_schedule.HeaderRow, c))),
            colorKey = _schedule.Key.Select(k => new { text = k.Text, fill = k.Fill }),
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
            tools = _tools,
            schedule,
            scheduleError = _scheduleError,
            defaultDataFolder = SettingsStore.DefaultFolder,
            recent = RecentForPage(),
            imageBase = $"https://{ImageHost}/",
            version = AppVersion.Display,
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
            SavePicture(found.Bytes, found.Ext, partNo);
            Log.Info($"Picture: saved {partNo} ({found.Bytes.Length:N0} bytes)");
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
    private void SavePicture(byte[] bytes, string ext, string? fromDavenport = null)
    {
        var dir = Path.Combine(_settings.EffectiveDataFolder, "images");
        Directory.CreateDirectory(dir);
        var name = Guid.NewGuid().ToString("N")[..12] + ext;
        File.WriteAllBytes(Path.Combine(dir, name), bytes);
        Post(new { type = "pictureSaved", picture = "images/" + name, fromDavenport });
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
