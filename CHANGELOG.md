# Changelog

All notable changes to StorageSense are documented here. This project follows
[Semantic Versioning](https://semver.org/).

## 2.1.0 - 2026-12-06

### Added
- **Elevate permissions** toggle in the dashboard header. Arming it asks for
  confirmation, then the workspace password again; while it is armed every
  protected-path check in Core is lifted, so archives, duplicate copies and
  folders inside Windows, Program Files and other system locations can be
  removed. Switching it off needs no password, and locking or closing the app
  clears it. Deletions stay permanent unless the Recycle Bin option is on.

### Changed
- The Explorer page is one continuous surface: folder tree, folder header and
  contents list share a single card, split by hairline rules instead of three
  floating cards with gaps.
- The Explorer folder tree is wider (400 px, 340 px minimum) with taller rows
  and slightly larger names, so deep paths truncate less often.
- Duplicate rows mark policy-protected copies in red while elevated, and
  "Delete all safe copies" now takes them too, keeping the copy closest to the
  system while still leaving one copy per group.
- `DISCLAIMER.md`: no-warranty, no-liability agreement covering permanent
  deletion and elevated mode, linked from the README.
- Version metadata is now 2.1.0.

## 2.0.0 - 2026-12-04

### Added
- Whole-machine recovery scope: every ready fixed drive is monitored by default,
  so an archive extracted anywhere is verified and cleaned up, not just one in
  Downloads.
- "Limit to specific folders" switch on the Recovery page. It is off by default;
  while it is off the monitored-folder list is disabled and dimmed, and the
  engine covers every local drive.
- Deep file watchers on the standard user content folders (Downloads, Desktop,
  Documents, Videos, Pictures, Music), shallow change watchers on each drive
  root, and a periodic catalog sweep for everything in between.

### Changed
- The recovery feature is labelled **Auto Delete ZFILES** throughout the app:
  sidebar entry, page heading, dashboard card, tray menu and toasts.
- The sidebar version line is read from the assembly instead of a hardcoded
  string, so it now reports v2.0.0 and follows future version bumps.
- Recovery catalog discovery uses the effective scope instead of a fixed folder
  list. Status lines, toasts and the tray text report the active scope.
- Whole-machine scope verifies only archives that appear while the engine is
  running, or that an extractor is observed working on, so a first sweep does
  not inspect years of pre-existing archives.
- Version metadata is now 2.0.0.

## 1.1.0 – 2026-12-04

### Added
- Dragging the title bar while in full screen now drops the window into a
  normal frame at the pointer position instead of doing nothing.
- Version metadata is surfaced in Settings → About.

### Changed
- Duplicate group selection and sequential extraction handling were tightened.
- Package metadata (version, product, description) refreshed.

## 1.0.0 — 2026-12-04

### Added
- Live dashboard: drive capacity, used/free space, storage by category, largest
  files and folders, duplicate savings, recovery totals.
- Incremental filesystem indexer backed by SQLite, with cancellable scans.
- Duplicate detection: size grouping confirmed by SHA-256, with auto-select that
  keeps one copy per group and protected-path exclusion.
- Archive inspection for ZIP, RAR, RAR5, 7Z, TAR, GZ, BZ2, XZ, TGZ, CAB and
  split volumes, verified entry-by-entry through SharpCompress, UnRAR or 7-Zip.
- Indexed two-pane Explorer with live sizes, search, sorting and installed-app
  inventory.
- Automatic storage recovery: watcher state machine (Manual / Confirmation /
  Fully automatic) that removes a source archive only after the extracted copy
  is verified.
- Optional startup password lock (PBKDF2-SHA256).
- Full-screen shell integration with taskbar hiding, custom window chrome and a
  tray icon.
- Dark and light themes.
- QA harness covering path policy, indexing, duplicates, deletion, Recycle Bin,
  archive verification, multi-volume sets, encrypted archives, recovery modes and
  extracted-copy removal.
