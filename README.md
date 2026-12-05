# StorageSense

A Windows storage manager with a live dashboard, SHA-256 duplicate detection, archive verification, an indexed file explorer, and automatic post-extraction cleanup that only removes an archive after the extracted copy has been verified.

Everything runs locally. No telemetry, no cloud service, no account, and no administrator requirement.

[![build](https://github.com/g18x/StorageSense/actions/workflows/build.yml/badge.svg)](https://github.com/g18x/StorageSense/actions/workflows/build.yml)
[![license](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)
[![platform](https://img.shields.io/badge/platform-Windows%2010%20%7C%2011-0078D4.svg)](#requirements)
[![.NET](https://img.shields.io/badge/.NET-8.0-512BD4.svg)](https://dotnet.microsoft.com/)

![Dashboard](docs/dashboard.png)

## Download

Grab the latest self-contained build from [Releases](https://github.com/g18x/StorageSense/releases/latest):

```
StorageSense.exe
```

Single file, `win-x64`, no .NET install required. Verify it against the published checksum:

```powershell
Get-FileHash .\StorageSense.exe -Algorithm SHA256
```

## Requirements

- Windows 10 or Windows 11, 64-bit
- ~70 MB free disk space
- WinRAR / 7-Zip are optional; without them ZIP, TAR and 7-Zip content is still verified through the bundled engine

## First run

1. **Scan now** on the Dashboard indexes the selected roots (default `C:\`, system folders included).
2. The index lives in `%LOCALAPPDATA%\StorageSense\index.db`; scans are incremental and can be cancelled.
3. Explorer reads the live filesystem for folders the index has not covered yet, and shows indexed sizes where they exist.

Scanning modifies nothing. Deletions always go through the Recycle Bin unless that setting is turned off.

The window opens full screen with the taskbar hidden.

| Key / control | Action |
|---|---|
| `F11` | Toggle full screen |
| `Esc` | Leave full screen (close the app from the title bar) |
| Title-bar maximize | Enter or leave full screen |
| Double-click title bar | Same |

Close the window or use the title-bar close button to exit. A tray icon is also created at startup.

## Pages

### Dashboard

Live drive capacity, used/free space, storage-by-category, largest files and folders, duplicate savings, and recovery totals. Values come from the drive APIs and the local index; nothing is estimated.

The header carries an **Elevate permissions** toggle. Arming it takes a confirmation plus your workspace password, then removes every protected-path check in the app; it drops back to normal when you switch it off, lock the workspace, or exit. See the [disclaimer](DISCLAIMER.md) before you use it.

### Duplicates

Files are grouped by size, then confirmed by SHA-256. Groups can be filtered, expanded, and partially selected; auto-select keeps at least one copy in every group. System and protected locations are marked and excluded from bulk selection. Deleting moves files to the Recycle Bin after confirmation.

While elevated mode is armed, protected copies are listed in red and become eligible for bulk removal; the copy kept is the one closest to the system, and one copy per group always stays.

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

Watches every ready local drive by default — not just Downloads — detects finished downloads, follows extraction processes, and verifies the result before removing the source archive. One switch narrows the scope to a list of folders you choose; while that switch is off the folder list is disabled and the whole machine is in scope.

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
dotnet build src/StorageSense.App/StorageSense.App.csproj -c Debug
```

Publish the single-file executable:

```
dotnet publish src/StorageSense.App/StorageSense.App.csproj -c Release -o dist
```

Output: `dist/StorageSense.exe` plus `StorageSense.Core.pdb`.

### Tests

```
dotnet build tools/StorageSense.Qa/StorageSense.Qa.csproj -c Debug
dotnet run --project tools/StorageSense.Qa/StorageSense.Qa.csproj -c Debug --no-build
```

The QA harness builds real archives (ZIP, TAR, split sets), verifies them through the same engine the app uses, runs the recovery state machine in Manual / Confirmation / Fully automatic / denied modes, and checks deletion behavior. RAR-specific cases skip automatically when WinRAR is not installed.

```
PASS 21   FAIL 0   SKIP 0
```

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
- Recovery watches every fixed drive by default. Pre-existing archives are catalogued but only archives that appear while the engine is running, or that an extractor is seen working on, are verified and queued. Narrow the scope to specific folders from the Recovery page when you want a tighter net.
- The UI ships in English only.
- WinRAR-specific workflows use the installed WinRAR/UnRAR binaries when present; otherwise the SharpCompress path handles RAR, ZIP, TAR and 7-Zip content.

## Contributing

Issues and pull requests are welcome. Run the QA harness before opening a PR — it builds real archives and exercises the recovery state machine end to end.

## License

MIT. See [LICENSE](LICENSE).

## Disclaimer — read before you run it

StorageSense deletes files. With elevated mode armed it will delete protected system
locations, including files under `Windows` and `Program Files`. When the Recycle Bin
option is off, a deletion is permanent.

The software is provided **"as is"**, with no warranty, and the author and copyright
holder (**StorageSense Labs**) accepts **no liability** for anything that happens to your
computer, your data, or anything else as a result of using it — including data loss, a
corrupted or unbootable Windows installation, broken applications, lost work or lost
income. You are responsible for your own backups.

Running it means you accept that. Full text: [DISCLAIMER.md](DISCLAIMER.md).

