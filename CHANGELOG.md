# Changelog

All notable changes to StorageSense are documented here. This project follows
[Semantic Versioning](https://semver.org/).

## 1.1.0 — 2026-12-04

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
