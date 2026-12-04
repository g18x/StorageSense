# Changelog

All notable changes to StorageSense are documented here. This project follows
[Semantic Versioning](https://semver.org/).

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
