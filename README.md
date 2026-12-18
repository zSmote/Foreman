# Foreman

A small Windows app for Waterbury Screw Machine: Home, Davenport Parts, Schedule, Job Prints and Layouts, Tooling and Configuration.

## Running it

1. Unzip `Foreman.zip` anywhere (Desktop, `C:\Tools`, a USB stick). Nothing to install. Keep the `Data`
   folder next to `Foreman.exe`: it holds the Davenport catalog, which is loaded into
   Davenport Parts by itself the first time Foreman starts.
2. Double-click it. Windows may say "Windows protected your PC" because the file isn't signed yet:
   click **More info**, then **Run anyway**.
3. On first start Foreman opens **Configuration**. Put in the folder that holds the shop schedule
   (for example `\\SERVER\Shared\Schedule` or `S:\Schedule`), pick the schedule file, set
   press **Check the files**, then **Save**. If jobs show up in the wrong place, open the **Schedule** tab, unfold
   **Only if the schedule looks wrong** and set **Row with the column names** (2 on the shop schedule).

Needs Windows 10 or 11 (64-bit). It uses the Edge WebView2 runtime that ships with Windows.

## What it touches

- **The shop schedule:** read with sharing that lets Excel and everyone else keep working. Edits made with
  **Edit** on the Schedule page are written into the file (.xlsx / .xlsm only) only when you press Save, and only if
  nobody has it open in Excel and nobody changed the same cells since it was loaded. A backup copy goes to
  `%APPDATA%\Foreman\Schedule backups` first (the newest 50 are kept). Formatting, formulas and other sheets are kept.
  "Open in Excel" opens a read-only temp copy. **Print** prints straight from Foreman: the whole
  schedule in color, landscape, fit to the page width, with the notes at the bottom.
- **Other people come first:** Foreman never holds the schedule open. It reads a copy into memory, won't save while
  someone has the workbook open in Excel, does all its work on the copy, and only holds the file for the moment it
  writes. If someone saved in the meantime it starts over from their version. It watches the folder, so their saves
  show up in Foreman within a couple of seconds.
- **Layouts:** "New layout" (in a job's folder, or on a search result) fills in the shop's Tool Set Up Sheet inside
  Foreman and saves it as a Word file in that job's folder. Clicking a saved layout opens it in the same editor. Pick
  the blank under Configuration > Folders > Blank layout. A .doc blank is turned into .docx once by Word in the
  background (kept in `%APPDATA%\Foreman\layout-template.docx`); the blank itself is never changed. Before a layout is
  saved over, a copy goes to `%APPDATA%\Foreman\Layout backups`.
- **Clean Up (viewer):** turns a scanned set-up sheet into a clean layout. Windows' own text reader (offline, built
  into Windows 10/11) reads the page; Foreman lines it up with the blank form by its printed labels and puts each word
  in its box, cuts out the sketch, then shows the scan and the new layout side by side to check and fix. "Save as new
  layout" adds it to the job folder; "Replace old layout" saves it and removes the scan (a copy goes to Layout backups).
- **Recent changes on Home:** when someone else saves the schedule, Foreman compares it with the last copy it saw
  and lists what changed and who saved it (from the workbook's "last saved by"). Kept in
  `%APPDATA%\Foreman\activity.json` and `schedule-snapshot.json`.
- **Purchase Orders (Visual EstiTrack):** EstiTrack is a Visual FoxPro program and keeps its data in .dbf tables.
  Pick that folder under Configuration > Shop files > EstiTrack data (or from the Purchase Orders page). Foreman
  only ever reads those files, shared, so EstiTrack keeps working; nothing in EstiTrack is changed. It finds the PO
  table and the PO lines table by their names and columns; **Tables…** on the page picks them by hand if the guess is wrong.
- **Settings:** `%APPDATA%\Foreman\settings.json`
- **Davenport parts list:** `%APPDATA%\Foreman\parts.json` (or the folder set under "Save parts in"), with part
  pictures in an `images` folder next to it. A `.bak` of the previous version is kept on every save.
- **Tooling websites:** the tiles are saved in `settings.json`. Sites open in Foreman's own browser, which keeps
  its sign-ins in `%LOCALAPPDATA%\Foreman\WebView2`. (An old `tooling.json` from earlier builds is left alone.)
- **Part pictures from Davenport:** fetched from Davenport's parts portal (portal.brinkmanig.com) by part number.
- **Prints and layouts folder:** browsed like a file explorer, but never outside that folder. Files and folders
  can be renamed and deleted there. Deletes go to the Recycle Bin on a local drive; on a network drive Windows has
  no Recycle Bin, so Foreman warns that the delete is permanent before doing it.
  Recently opened files are listed in `%APPDATA%\Foreman\recent.json`.
- **Search prints by tap or drill size:** type a size like `1/4-20`, `#10-32`, `M6x1`, `#7`, `F drill`, `17/64` or `.201`
  in Job Prints and Layouts and Foreman lists every print and layout that calls for it, with the words around it.
  Foreman reads the words in the PDFs and Word layouts in the background (scanned prints and pictures with Windows'
  own text reader, offline) and keeps them in `%APPDATA%\Foreman\print-text.json`, so after the first time only new
  or changed files are read. The files themselves are only read, never changed.

## Updates

Configuration > Updates shows the version you have and checks GitHub (the `zSmote/Foreman` releases) when
Foreman starts and every 4 hours. **Install and restart** downloads the new `Foreman.zip`, swaps in the new
`Foreman.exe` and `Data` folder, and reopens Foreman. Settings, parts, website tiles and pictures aren't touched.

The repository is public, so no sign-in is needed. (If it's ever made private again, the Updates tab offers a place
for a read-only GitHub token, stored encrypted for your Windows account and only sent to api.github.com.)

New versions are published by pushing a tag like `v1.0.0-beta.2`: the Release workflow builds Foreman.zip and
attaches it to a GitHub release. Release notes go in `release-notes/<tag>.md`.

## Shortcuts

- `Ctrl+J`: Job Prints and Layouts
- `Ctrl+F`: search on the current screen
- `F5`: refresh the schedule

## Building from source

Install the .NET 10 SDK, then from `src/Foreman`:

```
dotnet publish -c Release -r win-x64 -o publish
```

That writes a single self-contained `publish\Foreman.exe`.

## Where things live

- `src/Foreman/wwwroot/index.html`: all screens and styling. Open it in a browser to preview with sample data.
- `src/Foreman/MainForm.cs`: the window, and the file work behind the screens.
- `src/Foreman/Core/ScheduleReader.cs`: reads the Excel schedule (.xlsx, .xlsm, .xlsb, .xls).
- `src/Foreman/Core/Part.cs`: the Davenport part fields.
- `src/Foreman/Core/DavenportPictures.cs`: fetches part photos from Davenport's portal.
- `src/Foreman/Core/JobFiles.cs`: searches the prints and layouts folder.

## Tooling

Tooling shows the websites the shop uses as big tiles. MSC Direct and ISMS (International Screw Machine Supply)
are there to start. Click a tile and the site opens inside Foreman, with back, forward, reload, the site's home
page, and a box for a web address or a Google search. **Import website** (or the dashed tile) adds one: name,
address, an optional note, a color and a logo. Hover a tile and click ••• to edit or remove it.

Logos: pick one with **Choose logo…**, or leave it blank and Foreman takes the site's own logo the first time
the site is opened in Foreman (the picture in its header marked as the logo, or its home-screen icon), the way a
browser picks a bookmark icon. Logos are kept in `images\sites` in the data folder. Until then the tile shows
the site's initials.
