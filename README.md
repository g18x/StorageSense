# StorageSense

StorageSense is a Windows storage manager: a live dashboard, SHA-256 duplicate detection, archive inspection, an indexed file explorer, and automatic archive recovery that removes an archive only after the extracted copy is verified.

Everything runs locally. There is no telemetry, no cloud service, and no administrator requirement.

![Dashboard](docs/dashboard.png)

## Run it

```
dist\StorageSense.exe
```

The published build is self-contained (`win-x64`), so it runs without installing .NET. Requirements: Windows 10 or 11, 64-bit.

The window opens full screen with the taskbar hidden.

| Key / control | Action |
|---|---|
| `F11` | Toggle full screen |
| `Esc` | Leave full screen (close the app from the title bar) |
| Title-bar maximize | Enter or leave full screen |
| Double-click title bar | Same |

Close the window or use the title-bar close button to exit. A tray icon is also created at startup.

## First run

1. **Scan now** on the Dashboard indexes the selected roots (default `C:\`, system folders included).
2. The index lives in `%LOCALAPPDATA%\StorageSense\index.db`; scans are incremental and can be cancelled.
3. Explorer reads the live filesystem for folders the index has not covered yet, and shows indexed sizes where they exist.

No files are modified by scanning. Deletions always go through the Recycle Bin unless that setting is turned off.

## Pages

### Dashboard
Live drive capacity, used/free space, storage-by-category, largest files and folders, duplicate savings, and recovery totals. Values come from the drive APIs and the local index; nothing is estimated.

### Duplicates
Files are grouped by size, then confirmed by SHA-256. Groups can be filtered, expanded, and partially selected; auto-select keeps at least one copy in every group. System and protected locations are marked and excluded from bulk selection. Deleting moves files to the Recycle Bin after confirmation.

### Archives
Finds archive sets: ZIP, RAR, RAR5, 7Z, TAR, GZ, BZ2, XZ, TGZ, CAB, and split volumes (`.part1.rar`, `.r00`, `.z01`, …).

Verification checks the extracted content itself, never the folder name:
- SharpCompress reads the archive and compares every entry name, size, and CRC32 (deep verification).
- `UnRAR.exe` is used for RAR/RAR5 sets it can open more reliably.
- 7-Zip is used as a second fallback when present.
- Split and multi-volume sets must be complete before an archive is eligible.
- Header-encrypted archives are listed but never auto-removed.

### Explorer
Two-pane browser over the index and the live filesystem:
- lazy folder tree with indexed sizes and counts;
- search by name across the index;
- sortable Contents table (name, type, size, modified) in both directions;
- per-folder totals as a percentage of the parent and the drive;
- protected / inaccessible markers;
- installed-app inventory.

Folder sizes show `—` until the folder is indexed; files are measured live.

![Explorer](docs/explorer.png)

### Automatic Storage Recovery
Watches folders you nominate, detects finished downloads, follows extraction processes, and verifies the result before removing the source archive.

Modes:
- **Manual** — record verified extractions; removal only when you press the button.
- **Confirmation** — queue verified archives and ask before each removal.
- **Fully automatic** — remove a verified archive after every gate passes (checksum verification required unless size-only verification is explicitly enabled).

Safety gates, all of which must pass:
1. The archive has stopped changing for the settle window and no `.part` / `.crdownload` / temporary sibling is present.
2. All volumes of a split set are present and complete.
3. The destination copy exists and matches entry-for-entry.
4. Verification is CRC32 (or size-only when encrypted content makes CRC impossible and the option is on).
5. The archive is not in a protected/system location.
6. The archive has not changed since verification.
7. In Confirmation mode, a human approved the specific record.

Read-only extractions, failed extractions, partial sets, and unrelated files are left alone. Every decision is written to `%LOCALAPPDATA%\StorageSense\logs`.

WinRAR (`WinRAR.exe` / `UnRAR.exe`) is detected at the usual install paths. The app works without WinRAR using the bundled SharpCompress path and an optional 7-Zip install. It never waits on the WinRAR window closing: process exit, filesystem state, and archive contents are inspected directly.

## Where data lives

```
%LOCALAPPDATA%\StorageSense\
  index.db        SQLite index + recovery records
  settings.json   user settings
  logs\           rolling text logs
  crash\          unhandled exception reports (if any)
```

Deleting this folder resets the app. The app never writes outside this directory and the Recycle Bin.

## Build

```
dotnet build StorageSense/src/StorageSense.App/StorageSense.App.csproj -c Debug
```

Publish the single-file executable:

```
dotnet publish StorageSense/src/StorageSense.App/StorageSense.App.csproj -c Release -o StorageSense/dist
```

Output: `StorageSense/dist/StorageSense.exe` plus `StorageSense.Core.pdb`.

### Tests

```
dotnet build StorageSense/tools/StorageSense.Qa/StorageSense.Qa.csproj -c Debug
dotnet run --project StorageSense/tools/StorageSense.Qa/StorageSense.Qa.csproj -c Debug --no-build
```

The QA harness builds real archives (ZIP, TAR, split sets), verifies them through the same engine the app uses, runs the recovery state machine in Manual / Confirmation / Fully automatic / denied modes, and checks deletion behavior. Last run: `PASS 21 FAIL 0 SKIP 0`.

The UI was smoke-tested by automating all seven pages at 1920×1080 with the taskbar hidden; the screenshots in `docs/` are from the published build.

## Architecture

```
src/StorageSense.Core    net8.0-windows class library
  Scanner.cs             incremental filesystem indexer
  IndexDatabase.cs       SQLite schema, queries, aggregates
  DuplicateFinder.cs     size grouping + SHA-256 confirmation
  ArchiveEngine.cs       SharpCompress / UnRAR / 7-Zip verification
  ArchiveSets.cs         split-volume and nested-set detection
  RecoveryService.cs     watcher state machine and approval queue
  Deletion.cs            Recycle Bin and protected-path policy
  InstalledApps.cs       registry inventory
  Settings.cs            JSON settings store
  Logging.cs             rolling file log + crash reports

src/StorageSense.App     WPF UI (net8.0-windows, win-x64)
  Views/                 Dashboard, Duplicates, Archives, Explorer,
                         Recovery, Activity, Settings
  Themes/                Dark.xaml, Light.xaml, Controls.xaml
  Interop/ShellFullscreen.cs  monitor fill + taskbar hide
  MainWindow.xaml        custom chrome, full-screen host, tray

tools/StorageSense.Qa    console test harness
```

Dependencies: `Microsoft.Data.Sqlite` 8.0.21, `SharpCompress` 0.50.12, `System.Management` 8.0.0. Everything else is the .NET 8 / WPF base.

## Known limitations

- Duplicate deletion updates the duplicate list immediately, but folder aggregates in the Explorer tree stay stale until the next scan.
- Header-encrypted archives can be detected and reported, but encrypted entry contents cannot be CRC-verified without the password; they are never auto-removed.
- Size-only verification is a deliberate opt-in for archives whose contents cannot be read (encrypted payloads). It checks directory structure, entry names, and sizes, not bytes.
- Explorer folder sizes for unindexed folders are measured live and can be slower on network or very large trees; the index makes repeat visits instant.
- Recovery watches the configured folders only. Archives that are extracted outside a monitored folder are still verified when opened in Archives, but are not auto-removed.
- The UI ships in English only.
- WinRAR-specific workflows use the installed WinRAR/UnRAR binaries when present; otherwise the SharpCompress path handles RAR, ZIP, TAR and 7-Zip content.
