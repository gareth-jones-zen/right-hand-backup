# right-hand-backup

Backs up the small files your background tools keep outside a repo: their state, their queues, and their records of
what they've already done. It takes a snapshot only when something has changed, keeps a sensible spread of them, and
puts them back with a restore that shows what it would change before it changes anything.

Those files are usually tiny, and losing one is rarely a disaster, but it is rarely harmless either: a lost queue is
work silently dropped, and a lost record of what was done is something done twice. **The bigger risk is restoring
stale state**, such as a day-old record of bookings put back over today's, so a restore goes to a staging folder
first, says file by file how the snapshot compares with what's live, and flags the records that stop something being
done twice.

```
right-hand-backup run
```

```
Snapshot 2026-11-19-2339: 540 files, 3.1 MB, in C:\Users\me\OneDrive\right-hand-backup\MYPC.
```

```
right-hand-backup restore
```

```
Snapshot 2026-11-19-2339 from MYPC (taken 19/11/2026 23:39), compared with live:
  older      my-tool/bookings.json     snapshot 19/11 23:35, live 19/11 23:41  [!]
  new        my-tool/handlers/1.json   snapshot 19/11 22:10, not there live
  same       my-tool/queue.json
3 files: 1 new, 1 same, 1 older.
[!] This file stops something being done twice (a booking, a forward), and the snapshot's copy is older than
    the live one: ...
Copied to C:\Users\me\AppData\Local\right-hand-backup\restore\MYPC-2026-11-19-2339; nothing live was changed.
```

## Install

Windows (x64) only; nothing else is needed.

1. Download `right-hand-backup-<version>-win-x64.zip` from [Releases](https://github.com/gareth-jones-zen/right-hand-backup/releases).
2. Unzip it to a folder that will stay put, such as `%LOCALAPPDATA%\Programs\right-hand-backup`.
3. `right-hand-backup config` creates the settings file; name your folders and files (below).
4. `right-hand-backup run --dry-run` lists what a run would copy: **read it once**, to be sure nothing sensitive is
   in it. `right-hand-backup run` takes the first snapshot.
5. `right-hand-backup autostart on` keeps it going by itself: every 2 hours, at logon, and 5 minutes after each
   unlock (which catches up after sleep).

## How a run works

1. **It walks each source folder** for the files its `include` patterns name, less its `exclude` patterns.
2. **A quiet pass:** it copies every file (reading alongside the program that owns it, so nothing is locked), then
   hashes each one again. If any changed meanwhile, it does the whole pass again, up to three times, so **the
   snapshot is one moment**: a queue and the record that must match it are never from different times. After the
   third try it takes what it has and says which files were still changing (in its output, log and manifest). A file
   another program holds without sharing is skipped and listed; one skipped three runs in a row is notified.
3. **If nothing changed** since the last snapshot (the same files with the same SHA-256), nothing is written, so a
   synced folder isn't churned. Either way, `latest.json` records when it last checked.
4. **Otherwise it writes a snapshot**, `<destination>\<machine>\YYYY-MM-DD-HHmm\`, with a folder per source and a
   `manifest.json` (each file's path, size, SHA-256 and time; what was skipped, refused or still changing). It is
   written as `.partial` and renamed when complete, so a half-written one never looks real. A destination that syncs
   (OneDrive) can hold a folder it is still uploading, so the rename is tried again after 2, 5, 10 and 20 seconds
   before the run gives up.
5. **It removes old snapshots** by the `[keep]` rules: everything from the last 48 hours, then the newest of each day
   for 30 days, then the newest of each week for 12 weeks. The newest is always kept. Only folders it wrote (named as
   snapshots, holding a manifest) are ever deleted, bottom-up, with the read-only mark cleared on each file and folder
   just before it goes (below); a link or junction inside one is removed, never followed. The log says "removed 3 old
   snapshots: ...". Each delete is retried the same way; one that still fails is logged ("couldn't remove old
   snapshot ... yet") and tried again next run, and doesn't fail the run: the snapshot it has just written is good
   either way. In a OneDrive folder, removed snapshots go to OneDrive's recycle bin.

**OneDrive marks synced folders read-only.** Its sync client (reported since version 24.171, September 2024) sets
the read-only attribute on folders it has synced: every folder in a snapshot, the snapshot folder itself and the
folders above it, once uploaded (as cloud-file placeholders); the files inside aren't marked, and it isn't tied to
"Always keep on this device". Explorer ignores the mark on a folder, but Windows won't delete a read-only folder ("Access to the path
is denied"), so 0.3.0 and earlier, which cleared it on files only, never removed an old snapshot from a OneDrive
destination. 0.4.0 clears it on folders too; **the first run after upgrading removes the backlog** in one go, down to
the `[keep]` rules (`run --dry-run` lists what it would remove).

**What's never copied, whatever the settings say:** Edge and other browser profiles (`*edge-profile*`, `User Data`),
cookies and saved passwords, sign-in token caches (`msal-cache*`, `*token-cache*`), credentials files
(`.credentials.json`, `credentials.json`), keys and certificates (`.ssh`, `.gnupg`, `*.pfx`, `*.p12`, `*.pem`,
`*.key`), contact cards (`*.vcf`) and org-directory's state (personal contact details). A careless include, `**` or
`*.json` in a folder holding a token cache, can't copy one: it's listed as blocked instead. **Signing in again is the
safer recovery.** The same list applies to a restore.

**Safety:** if the files to copy come to more than `max_snapshot_mb` (default 50), nothing is written and you're
told at once: something big got included. A run that fails is logged and notified on the third failure in a row (a
run on waking can find the synced folder not there yet), once, until a run succeeds. **Just after a wake or logon**
(within `settle_minutes`, default 5; 0.4.0), a scheduled run that fails for a passing reason (a file held open by
antivirus or OneDrive, the network not back) is retried in the same run, after 15 seconds and then every 30, until it
works or the window has passed (background-tools-lib's `Settle`); the log says "settle: held, not notified". Only the
try after the window counts as a failure, with "(also failing since 08:44, just after waking)" on its log line and
notification. The run lock is taken inside each try, so a run by hand isn't kept waiting. The state file, the
manifests and `restore --apply`'s writes are replaced with a retry that names the file if it's still held.

**No extra encryption.** Snapshots are as protected as the folder they go to: choose one your organisation governs
(OneDrive for work encrypts at rest). A key would be one more thing to lose, and Windows' own (DPAPI) is tied to the
machine, which defeats a restore on a new one.

## A whole folder: a copy and a git bundle

Snapshots are for small files. **For a whole folder there are two one-way copies**, made in the same run, after the
snapshot, so they need no task of their own. Each is optional.

**`[[mirror]]`: a copy of a folder, kept the same as it.** Every file below `folder`, less `exclude` and the files on
the list above, copied to `to`: a file new or changed since the last run (by size and time) is copied to a part-file and
moved over the old one, with the original's time; one no longer in the folder is deleted from the copy, and a folder
left empty is removed. Nothing is ever written into `folder`. Links and junctions aren't followed. A file another
program holds is skipped, and copied at the next run. A note at the top of the copy, `READ-ME-this-is-a-copy.txt`,
says it's a copy: anything changed or added there is overwritten or deleted at the next run.

**It stops, changing nothing in the copy, and tells you at once** when:

- more than `max_deletes` files (default 100) would be deleted in one run: a folder that's been damaged, emptied or
  rolled back shouldn't empty its copy. If the deletions are what you meant (a big tidy-up), run
  `right-hand-backup run --allow-deletes` by hand, once;
- `folder` has no files but the copy has some, or `folder` isn't there;
- the folder comes to more than `max_mb` (default 2000): something big has been added, or an exclude is missing.

A copy into OneDrive keeps OneDrive's own version history and recycle bin for each file behind it.

**`[bundle]`: a git repo's whole history as one file.** At most once a calendar day, and only when the repo's refs have
changed since the last bundle (or the file has gone): `git bundle create --all` into a work folder beside the state
file, `git bundle verify`, then copied beside `to` and moved over it. **A bundle that fails either step never replaces
the last one**; the failure is logged, and notified on the third in a row, as a snapshot's is. One file is enough: it
holds every commit, so any point in the history can be restored from it (`git clone <file> <folder>`); a synced folder
keeps earlier versions of it too. git must be on the PATH.

`--dry-run` says what each would do. A failure in one doesn't stop the other, nor the snapshot.

## Restoring

```
right-hand-backup restore [SNAPSHOT] [--from MACHINE] [--only PATTERN ...] [--to DIR]
right-hand-backup restore [SNAPSHOT] [--from MACHINE] [--only PATTERN ...] --apply
```

1. **`restore`** checks the snapshot against its manifest (it refuses one that doesn't match), copies it to a staging
   folder (`[restore] staging`, or `--to`), and prints each file: **new** (not there live), **same**, **older** (the
   snapshot's copy was changed before the live one: restoring goes back in time), **newer**, **differs** (different
   content changed in the same second, or a live file that couldn't be read: treat it as older), or **refused** (a path
   on the list above) or **no source** (a source your settings don't have). New, older, newer and differs are written
   by `--apply`. Nothing live changes. The comparison is saved beside the files as `comparison.txt`.
2. **`restore --apply`** writes the new and changed files over live state. **It refuses** until a staging restore of
   that snapshot has been done (so you've seen what it will change), and **while any task in `[restore] stop_tasks`
   is running** (a tool working on its state as it's replaced would undo the restore, or act on half of it). Each live
   file it replaces is kept first, in `replaced-<time>` in the staging folder. Afterwards it names any of those tasks
   that is disabled (to enable again) or not registered (to register); one that was never stopped needs nothing.
3. **Files in `warn_if_older` are flagged `[!]`** when the snapshot's copy is older than the live one: records that
   stop something being done twice. Before starting their tool again, check what it has done since the snapshot.

`--only` restores just the files named ("source/path" patterns, repeatable): one damaged file, say.

**On a new machine:** install the tools and this one, restore **before** any task is registered (or the tools start
on empty state and redo things), `restore --from <old machine>`, read the comparison, `--apply`, then sign in again
and register the tasks. Sources are matched by name, so the new machine's settings decide where each one goes.

## Commands

```
right-hand-backup run [--dry-run]       take a snapshot if anything changed (--dry-run: list it, write nothing);
                                        then each [[mirror]] and the [bundle]
    --allow-deletes                     let a mirror delete more than max_deletes, this once
right-hand-backup list [--from MACHINE] the snapshots kept, and the other machines' folders
right-hand-backup verify [SNAPSHOT]     re-hash a snapshot against its manifest (default: the newest)
right-hand-backup restore [SNAPSHOT]    to a staging folder, compared with live (--apply to write it back)
right-hand-backup autostart on          run every few hours, at logon and after unlocking (off, restart, status)
right-hand-backup config                create the settings file (if missing) and say where it is
```

`--destination DIR` (before or after the command) uses another snapshots folder, to try it out without touching the
real one.

**Exit codes:** 0 done; 1 failed, refused, or a snapshot that doesn't match its manifest; 2 settings or arguments.

## Settings

`%APPDATA%\right-hand-backup\config.toml` by default (`--config` or `RIGHT_HAND_BACKUP_CONFIG` for another). Read
strictly: an unknown setting, or one of the wrong type, is an error that names it. Paths take `~` and environment
variables (`%LOCALAPPDATA%`); one that's not set is an error, not a folder named after it.

```toml
base = "base-config.toml"         # optional: settings shared with other tools; its [paths] are variables here
destination = "%OneDriveCommercial%/right-hand-backup"   # a folder per machine below it
machine = "%COMPUTERNAME%"        # optional: this PC's folder name (default the computer's name)
log_file = "..."                  # optional; default %LOCALAPPDATA%\right-hand-backup\right-hand-backup.log
state_file = "..."                # optional: only failures and files skipped in a row
max_snapshot_mb = 50
notify = true
settle_minutes = 5                # optional (0.4.0; usually in the base): retry a passing failure this long after a wake; 0: off

[schedule]                        # when the task runs (below)
every_minutes = 120
after_unlock_minutes = 5          # 0 for none

[keep]
all_hours = 48
daily_days = 30
weekly_weeks = 12

[[source]]
name = "my-tool"                  # its folder in each snapshot; letters, digits, '.', '_', '-'
folder = "%LOCALAPPDATA%/my-tool"
include = ["*.json", "handlers/**"]
exclude = ["*.bak-*", "*.tmp"]

[restore]
staging = "%LOCALAPPDATA%/right-hand-backup/restore"
stop_tasks = ["my-tool run"]      # Task Scheduler names
warn_if_older = ["my-tool/bookings.json"]

[[mirror]]                        # optional, one per folder (above)
name = "my-folder"
folder = "~/my-folder"
to = "%OneDriveCommercial%/my-folder-copy"   # never inside folder, nor overlapping destination
exclude = [".git", "**/.git"]     # patterns as in [[source]]; a folder matched is skipped whole
max_deletes = 100
max_mb = 2000

[bundle]                          # optional (above)
repo = "~/my-folder"
to = "%OneDriveCommercial%/right-hand-backup/my-folder.bundle"   # a file ending .bundle, outside the repo
```

**[schedule]** is background-tools-lib's shared scheduling table (WinBackground's `ScheduleSettings`), the same keys in
every tool: `every_minutes`, `daily_at` (with `every_minutes = 0`), `at_logon` (default true), `after_unlock_minutes`
(0 for none) set the task's triggers; `hours` ("08:00-18:00"), `days` ("Mon-Fri") and `end_date` limit when a run
takes a snapshot (outside them it says so and does nothing). The defaults are every 120 minutes, at logon and 5 minutes
after each unlock. **A change takes effect when you run `autostart on` again**: the task records its schedule, and
`autostart status` says when the settings no longer match it. The top-level `every_minutes` and `after_unlock_minutes`
of 0.2 and earlier still work, but not together with `[schedule]`.

**Where the task lives (0.4.0).** In Task Scheduler's `\right-hand\<username>\` folder (`RIGHT_HAND_TASK_FOLDER`
overrides it), and `autostart on` and `off` change only a task that runs this copy's exe, or one whose exe has gone
(background-tools-lib's "Tasks in a folder per user"). A task registered by an earlier version stays in the root folder
and keeps working; the next `autostart on` moves it there. `RIGHT_HAND_TASKS=off` refuses every task change.

**A refused change is one line (0.4.1).** When Task Scheduler refuses an `autostart` change (or the task is another
copy's), the command prints the reason, with "Run `autostart on` again in a minute." where retrying may help, and
exits 1.

**Patterns** are relative to the source folder, with `/` between folders: `*` and `?` stay within one folder, `**`
spans any number of them. So `*.json` is the folder's own JSON files, not its subfolders'; `handlers/**` is everything
below `handlers`; `**/*.json` is JSON anywhere. Case is ignored. A walk only goes into folders a pattern could reach,
so a large folder beside the files you want costs nothing. Links and junctions aren't followed.

**What to include:** what can't be recreated, or would be redone if lost: queues, records of what was sent, booked,
forwarded or raised, and anything a person decided by hand. **What to leave out:** caches a tool fetches again, logs,
temporary files, and anything with a sign-in in it (which the tool refuses anyway). The destination can't be inside a
source, or a source inside it.

## Building

.NET 11 (see `global.json`), with the shared libraries from
[background-tools-lib](https://github.com/gareth-jones-zen/background-tools-lib) checked out beside this repo:

```
dotnet test -c Release
dotnet publish src/RightHandBackup.Console -c Release -r win-x64 -o out    # Native AOT
```

A tag `vX.Y.Z` builds a release (`.github/workflows/release.yml`), against the library commit pinned there.
