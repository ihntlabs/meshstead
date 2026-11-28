# Workspace backups and a workspace history list (T13): design

Written 2026-11-28. Owner: Jeff. Status: draft for the owner's approval.

## Intent

Two things, decided with the owner on 2026-11-28:

1. **Nightly copies of every workspace disk**, kept on this machine. The live install (microVMs since 2026-11-20) has no
   workspace backup at all: the nightly job backs up the database, the key ring and artifacts; `deploy/backup-workspaces.sh` knows
   only the container backend's volumes and was never installed in the sandbox account's crontab. About 33 GB of workspaces (5
   machines) live only on this disk, and undo copies sit on the same disk. Shipping the copies elsewhere is for whoever runs the
   install to set up (owner: "Just copies of the disk. If someone wants to ship them off site that's for them to configure").
2. **A workspace history list in the files panel.** Undo already works per turn on the server (a copy before a turn first
   changes a workspace; undo of a turn and all later ones; redo; newest 10 for 7 days), but the page offers only the newest:
   `WorkspaceUndo.vue`, the bar above the composer, shows `checkpoints[0]` alone, so an older turn cannot be undone from the page
   at all. (I told the owner on 2026-11-28 that each turn had its own card; that was wrong, and he was told so.) The list is the
   place to undo or redo any of them.

Out (owner, 2026-11-28): moving container-backend workspaces into microVMs (the live install moved on 2026-11-20 and left them
as disposable; no other install exists). Points inside a turn, named checkpoints and restoring one file are not wanted now.

## What exists (checked 2026-11-28)

- `VmWorkspaceStore.FrozenCopyAsync(key, target, replace, limit, ct)`: the one copy primitive behind undo. Under the machine's hold
  (no boot, stop, removal or wake meanwhile), it syncs and freezes a running guest's `/workspace` (`fsfreeze`), copies the image
  with `cp --reflink=auto --sparse=always` to `<target>.partial`, fsyncs, thaws (a failed thaw kills the VMM), then renames. A
  sleeping machine's image is copied as it is. It refuses below the free-space floor (`BelowFloor`). The target must be a file in
  the key's `host/` folder.
- Each machine's workspace is a sparse ext4 image, `<vm>/k/<id16>/disks/workspace.img`; the host file system is ext4 (no reflink),
  so a copy costs the used size.
- `GET /api/threads/{threadId}/checkpoints` lists the thread's undo points the caller may see (newest first, at most ten) with
  `canUndo`, `canRedo`, `undone`, the agent, the time and, where the caller may read the workspace, the changed files; the chat
  store already holds them (`store.checkpoints`) and the undo/redo actions (`WorkspaceUndo.vue`).

## Approaches (backups)

- **A. In the sandbox service, reusing undo's frozen copy (chosen by the owner, 2026-11-28).** Consistent copies of running
  machines, the code undo's tests already cover, and a machine waking mid-copy waits on the same hold.
- B. A cron script copying only sleeping machines: misses or copies inconsistently a machine awake at backup time, and races the
  service on a wake.
- C. Copying each machine's newest undo point: only as fresh as that point; a workspace with none is never backed up.

## Goals (backups)

1. **Every night**, at `Sandbox:BackupHour` (default `3`, minute 30, after the database's 03:15) in the host's local time: the
   sandbox container is given the host's time zone (`/etc/localtime` read-only, never created on the host; no `TZ`, since an empty one means UTC; it runs on UTC today), my
   call, so the hour means what the owner's clock says. The
   service copies every kept machine's workspace (people's and rooms'; never scratch) with `FrozenCopyAsync` into its `host/`
   folder, then compresses it into the backup folder and removes the uncompressed copy, still under the key's gate (a workspace
   delete during it waits; a crash leaves only a `*.partial` the startup sweep removes). One machine at a time; microVM backend
   only (the container backend keeps its own script).
   **A running machine is frozen for its copy, for up to `Sandbox:BackupSeconds` (default 600)** (owner, 2026-11-28, option A:
   at that hour nearly every machine is asleep and is not frozen; an agent working then pauses on writes while its copy runs).
   Undo's own 30 s limit is unchanged.
2. **Where:** `Sandbox:BackupDirectory`, default `<vm>/backups` (beside `k/` and `shared/`, in the sandbox account, mode 0700);
   one folder per night `YYYY-MM-DD/`, holding `<id16>.img.zst` per machine and a `manifest.json` (each file's key, the
   machine's kind, its size before and after compression, the image's modification time, and the outcome). The key names a chat
   or a room by id only, never a title.
3. **Unchanged workspaces cost nothing:** a machine whose image has the same size and modification time as in the previous
   night's manifest gets a hard link to that night's file instead of a new copy (no freeze, no compression).
4. **Kept** `Sandbox:BackupDays` nights (default 14, from 1 to 365): older night folders are removed after a night completes.
5. **Never in the way:** a copy is made only while the free space is at least the image's used size plus the floor (5 GB),
   checked before each machine, not just at the start (the night records a skip); a machine whose copy fails or times
   out is recorded and the rest go on; a backup never changes or removes an undo point; the hold is per machine, so other
   machines' commands run meanwhile.
6. **Seen by the admin:** Admin → Sandbox shows the last night's time and counts (copied, unchanged, failed) and a warning
   when the last night had a failure or no night has completed in the last 36 hours. The sandbox's status carries this
   (`BackupSummary`, additive in the protocol).
7. **Restoring is a documented admin step**, not a button: with the sandbox service stopped, decompress a night's
   `<id16>.img.zst` to a new file beside `k/<id16>/disks/workspace.img`, then `mv` it over (never decompress over it: after an
   undo the redo point is a hard link to that file, and writing into it would change the redo point too), and start the
   service. The workspace's undo points are then newer than its files; the README says so. The README
   gives the commands and how to find the id16 of a chat or room (the manifest's keys, and an admin page or log line that names
   a thread's workspace key).
8. **Compression:** `zstd` (fast level, multi-threaded), added to the sandbox service image. A sparse image compresses its holes
   to nearly nothing.

## Goals (history list)

1. The files panel (`WorkspaceFilesPanel.vue`) gets a **History** section listing this chat's undo points for the workspace the
   panel's picker shows (my call: undo is per chat today, and a chat can touch several workspaces). `CheckpointView` gains the
   workspace's reference (additive), so the list filters by it. Each entry shows the agent, the time ("Today 14:02", as the bar says it), how many files it changed when that
   is known, whether it is undone, and Undo or Redo where the caller may (`canUndo`/`canRedo`), using the store's existing
   actions, their busy state and their confirmation for undoing later turns too.
2. Each entry has its own Undo or Redo with the same confirmation the bar has today ("this also undoes …", from `alsoUndoes`),
   so that confirmation moves from `WorkspaceUndo.vue`'s own state to something both use. No scrolling to a card: there is none
   for an older turn. The bar above the composer stays as it is.
3. Empty: "No undo points yet. One is kept before an agent first changes files in a turn (the newest 10, for 7 days)."

## Non-goals

- Off-site copies, encryption of copies, a restore button, backing up undo copies, a machine's system layer (what was installed
  around `/workspace`), or the container backend's volumes (its script stays as it is).
- Changes to undo itself.

## Anti-goals

- A backup that leaves a guest frozen, or that copies a running unfrozen disk.
- A backup that fills the disk: the floor is checked before each copy, not just at the start.
- Showing a chat's title or a person's name in the backup folder (ids only).

## Constraints

- Tests proportionate: one or two cases per rule; the frozen copy is already tested by undo's rows, so the backup rows test the
  schedule and folder logic with a fake clock and fake copier, and one KVM row checks a real night end to end.
- Persistence and concurrency matter here (a running machine is frozen): the hold and the thaw rules are undo's, unchanged.

## Left to the builder

Where the backup loop lives (a `BackgroundService` in the sandbox, like `IdleReaper`), how a night's time is computed across
daylight-saving changes, the manifest's exact shape, the history section's layout within the panel's existing style, and the
README wording.
