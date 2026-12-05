# Disclaimer, waiver and agreement

**Read this before you run StorageSense. By downloading, installing or running this
software you accept everything below. If you do not accept it, do not run it.**

## Short version

StorageSense deletes files. Sometimes permanently. It can be told to stop protecting
system locations. If something on your computer breaks, loses data, or stops booting
because of this software, that is on you, not on the author.

## What this software can do to a computer

- **Delete files and folders.** The whole point of the app. Removed files are gone
  unless the Recycle Bin option is switched on for that operation, and the Recycle Bin
  can be emptied by anything, including Windows itself.
- **Delete system and application data.** The *Elevate permissions* toggle removes
  every protected-path check. While it is armed, paths under `Windows`, `Program Files`,
  `ProgramData` and similar locations are no longer refused. Deleting the wrong file
  there can stop Windows from booting, break installed applications, or lock you out of
  the machine.
- **Remove archives automatically.** In *Fully automatic* mode, a verified archive is
  deleted without asking each time. Verification is checksum-based where possible, but
  no verification scheme is perfect.
- **Write to your disk.** It creates an index at `%LOCALAPPDATA%\StorageSense`,
  logs, settings and crash reports. It reads file metadata across the drives you scan.

## No warranty

The software is provided **"AS IS"**, without warranty of any kind, express or implied,
including but not limited to the warranties of merchantability, fitness for a particular
purpose, title and non-infringement. There is no guarantee that it is free of defects,
that it will detect every condition you care about, that it will not delete something
you wanted, or that it will run without interruption.

## No liability

To the maximum extent permitted by applicable law, the author and copyright holder of
StorageSense (**StorageSense Labs**) is **not liable** for any claim, damage, loss or
other liability — whether in contract, tort, strict liability or otherwise — arising
from, out of, or in connection with the software or its use. That includes, without
limitation:

- lost, deleted, corrupted or unrecoverable data;
- a computer that will not boot, a corrupted Windows installation, or a broken
  application;
- lost work, lost time, lost revenue, lost business, lost opportunity;
- damage to hardware, storage media or firmware;
- any damage caused by a third-party tool the app invokes (WinRAR, UnRAR, 7-Zip,
  Windows Shell / Recycle Bin APIs);
- anything that happens after the software was modified, repackaged, or redistributed
  by somebody else.

You use this software at your own risk. **You are responsible for your own backups.**
Back up anything you cannot afford to lose before you delete anything at all — and
especially before you arm elevated mode.

## Elevated mode is a loaded weapon

The elevation toggle exists so a user can clean out locations the app protects by
default. It is deliberate, it is loud, and it has no undo. Nothing in the app can
restore what that mode removes. Treat anything it offers to delete as already gone.

## No support obligation

There is no promise of support, maintenance, updates, fixes, or responses to issues.
Bugs may be fixed; they may not be. Features may change or disappear without notice.

## Acceptance

Running the software constitutes acceptance of this waiver. The [MIT License](LICENSE)
governs the source code; this notice supplements it and, where a jurisdiction does not
allow a particular exclusion, the remaining parts still apply in full.
