# Foreman

A small Windows app for Waterbury Screw Machine: Home, Davenport Parts, Schedule, Job Prints and Layouts, Tooling and Configuration.

## Running it

1. Unzip `Foreman.zip` anywhere (Desktop, `C:\Tools`, a USB stick). Nothing to install. Keep the `Data`
   folder next to `Foreman.exe`: it holds the Davenport and MSC catalogs, and the Davenport catalog is loaded into
   Davenport Parts by itself the first time Foreman starts.
2. Double-click it. Windows may say "Windows protected your PC" because the file isn't signed yet:
   click **More info**, then **Run anyway**.
3. On first start Foreman opens **Configuration**. Put in the folder that holds the shop schedule
   (for example `\\SERVER\Shared\Schedule` or `S:\Schedule`), pick the schedule file, set
   **Heading row** to the row with the column names (2 on the shop schedule), press **Test connection**, then **Save**.

Needs Windows 10 or 11 (64-bit). It uses the Edge WebView2 runtime that ships with Windows.

## What it touches

- **The shop schedule:** read with sharing that lets Excel and everyone else keep working. Edits made with
  **Edit** on the Schedule page are written into the file (.xlsx / .xlsm only) only when you press Save, and only if
  nobody has it open in Excel and nobody changed the same cells since it was loaded. A backup copy goes to
  `%APPDATA%\Foreman\Schedule backups` first (the newest 50 are kept). Formatting, formulas and other sheets are kept.
  "Open in Excel" opens a read-only temp copy.
- **Settings:** `%APPDATA%\Foreman\settings.json`
- **Davenport parts list:** `%APPDATA%\Foreman\parts.json` (or the folder set under "Save parts in"), with part
  pictures in an `images` folder next to it. A `.bak` of the previous version is kept on every save.
- **Tooling (drill bits and taps):** `tooling.json` in the same folder as the parts list.
- **Part pictures from Davenport:** fetched from Davenport's parts portal (portal.brinkmanig.com) by part number.
- **Prints and layouts folder:** read only. Foreman opens files there but never changes them.
  Recently opened files are listed in `%APPDATA%\Foreman\recent.json`.

## Updates

Configuration > Updates shows the version you have and checks GitHub (the `zSmote/Foreman` releases) when
Foreman starts and every 4 hours. **Install and restart** downloads the new `Foreman.zip`, swaps in the new
`Foreman.exe` and `Data` folder, and reopens Foreman. Settings, parts, tooling and pictures aren't touched.

The repository is private, so paste a read-only GitHub token there once (steps are on that screen). It's stored
encrypted for your Windows account in `%APPDATA%\Foreman\update-token.dat` and only sent to api.github.com.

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

## MSC catalog (2024 Big Book)

Tooling searches a built-in list of about 57,000 MSC item numbers taken from the 2024 MSC Big Book
(drills, taps, reamers, countersinks and counterbores). Type a size or description in the Tooling search,
and matches from the book show under your own items. **Add** copies one into your tooling;
Click a row for a preview: Foreman opens that one product page on MSC's site out of sight and shows its
picture, name, price and specs. **Open full page** shows the whole page inside Foreman. The book itself has no prices. Each row names the Big Book page it came from, so you can check it.

A filter panel beside the catalog results narrows them the way MSC's site does: brand, material, coating,
drill type, point angle, tap type, chamfer, thread limit and size system. **Browse with filters** works without typing anything.
The filter values are read from the Big Book descriptions, so an item the book didn't describe clearly can be missing from a filter.
