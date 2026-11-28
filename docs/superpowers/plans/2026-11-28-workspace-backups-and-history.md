# Workspace Backups and History List (T13) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Every night the sandbox keeps a compressed, consistent copy of every person's and room's workspace disk on this machine, and the files panel lists a chat's undo points so any of them can be undone or redone.

**Architecture:** In the sandbox service (microVM backend only), a `BackupScheduler` (a `BackgroundService` like `IdleReaper`) runs a night at `BackupHour:30` local time. `WorkspaceBackups.RunNightAsync` walks the store's keys and, per key, takes undo's frozen copy (`FrozenCopyAsync`, unchanged) into the key's `host/` folder, moves it, still under the key's locks, into the backup directory's `staging/` (same file system, a rename), releases the locks, and compresses it with `zstd` into `<vm>/backups/<date>/`; an asleep machine's unchanged image is hard-linked to the previous night's copy. A `BackupSummary` rides on the sandbox status to the Admin → Sandbox page. In the web app, `CheckpointView` gains its workspace reference and the files panel gets a History section built on the store's existing undo/redo actions.

**Tech Stack:** .NET 10 (xUnit v3 + Shouldly), zstd, Docker Compose, Vue 3 + vitest.

**Spec:** `docs/superpowers/specs/2026-11-28-workspace-backups-and-history-design.md` (approved by the owner 2026-11-28).

## Global Constraints

- Settings (`SandboxSettings`, compose `Sandbox__…` from `.env`): `BackupHour` 3 (0-23; `MESHSTEAD_WORKSPACE_BACKUP_HOUR`), `BackupSeconds` 600 (1-3600; `MESHSTEAD_WORKSPACE_BACKUP_SECONDS`), `BackupDays` 14 (1-365; `MESHSTEAD_BACKUP_DAYS`, the database's). A value out of range stops the start with a sentence (`MicroVmSettingsCheck`), never a fallback to containers. The backup directory is fixed: `<VmFolder>/backups` (inside the writable egress bind, on the same file system as `k/`), so no override is wired (spec Goal 2's setting dropped: a ruling).
- Night folder `YYYY-MM-DD/` (the local date the night started), mode 0700; per key `<id16>.img.zst`; `manifest.json` written last, by write-to-`.partial`, fsync, rename, after every archive is fsynced. A night folder without `manifest.json` is unfinished. `staging/` holds raw copies between the copy and the compression; the backup service empties it, and removes unfinished night folders, at its start. Files 0600, folders 0700.
- The key's locks are held only for the frozen copy and the rename into `staging/` (milliseconds after the copy): stop, delete, undo, redo, sleep and wake never wait on compression. A guest is never left frozen: `FrozenCopyAsync`'s freeze, thaw and kill rules are used unchanged with `limit = BackupSeconds`; undo's own limit (`CheckpointSeconds`) is unchanged.
- Disk: before a key's copy, free bytes on the backup directory's file system ≥ 2.2 × the image's used bytes (`st_blocks × 512`; the raw copy and, at worst, an incompressible archive, with a 10% margin) + the store's floor; checked again after the copy, before compression (1.1 × the staged copy's used bytes + floor); otherwise the key is `skipped`. A compression that fails (ENOSPC or other) removes its `.partial` and records `failed`.
- Retention never removes a key's newest archive, even one older than `BackupDays` (so a run of skipped or failed nights cannot age out the last good copy); a night folder whose every file is gone is removed.
- Exact copy, warnings (in `SandboxStatus.Warnings`): `Workspace backups: last night ({date}) {n} failed.`, `Workspace backups: last night ({date}) {n} skipped for want of disk space.` and `Workspace backups: none has finished since {time}.` (36 hours since the last finished night, or since the service started when none ever did). Admin line: `Workspace backups: {date} {HH:mm}, {copied} copied, {unchanged} unchanged, {skipped} skipped, {failed} failed.` and, before any night, `Workspace backups: none yet (nightly at {HH}:30).`
- Exact copy, history list: heading `History`; empty `No undo points yet. One is kept before an agent first changes files in a turn (the newest 10, for 7 days).`
- The container backend is unchanged (`deploy/backup-workspaces.sh` stays as it is).
- Tests proportionate (owner): one or two cases per rule; the frozen copy itself is already covered by undo's rows. Suites run on APPSVR2.

## Review Focus

1. A machine that wakes, is deleted, or is undone during its backup: the gate holds them off; a delete waits and then succeeds (Task 1 row with a delete queued during compression).
2. A night interrupted by a service restart: the next start sweeps `host/backup.partial` and a half-written night folder (no `manifest.json`) is completed or replaced by the next night, never counted (Task 1 row).
3. Daylight-saving days: the night runs once at the next 03:30 that exists; a skipped or repeated hour neither skips nor doubles a night (Task 2 unit row).
4. A restore by the README steps leaves a redo point unchanged (Task 3: the README step `mv`s a new file; no test, the reviewer checks the text against `LinkBeforeUndoAsync`).
5. A chat that touched two workspaces: the History list shows only the picked workspace's points, and undoing an older one names the later turns it takes (Task 4 row).

---

### Task 1: A backup night

**Files:**
- Create: `src/Meshstead.Sandbox.MicroVm/WorkspaceBackups.cs`
- Modify: `src/Meshstead.Sandbox.MicroVm/VmWorkspaceStore.cs` (`BackupCopyAsync`, `IsAsleep`, the sweep), `src/Meshstead.Sandbox.MicroVm/MicroVmBackend.cs` (exposes `Backups`), `src/Meshstead.Sandbox.Abstractions/SandboxSettings.cs`, `src/Meshstead.Sandbox/SandboxHost.cs` (`MicroVmSettingsCheck` ranges)
- Test: `tests/Meshstead.Sandbox.MicroVm.Tests/WorkspaceBackupsTests.cs` (non-KVM, the store's existing test doubles as `VmCheckpointTests` use them), one KVM row in `VmCheckpointTests.cs`

**Interfaces:**
- Produces: `VmWorkspaceStore.BackupCopyAsync(string key, string staged, Func<long, DateTime, bool> unchanged, TimeSpan limit, CancellationToken ct) -> Task<(BackupCopyOutcome Outcome, long ImageBytes, DateTime Modified)>` with `enum BackupCopyOutcome { Copied, Unchanged, Skipped, Failed }`: under the same hold-then-gate order `FrozenCopyAsync` takes (it calls the held copy directly, never `FrozenCopyAsync` from inside the locks), checks the key is still this install's and its disk is there (else `Failed`, nothing made, `host/` not recreated); when no VMM runs for the key it reads the image's size and modification time and, if `unchanged(size, time)`, returns `Unchanged` without copying (the decision is made under the locks); otherwise it checks the disk budget, records size and time while the guest is frozen, copies to `host/backup` (the held copy writes `host/backup.partial` first), and renames `host/backup` to `staged` (`rename(2)`, which fails across file systems). `SweepUnfinishedCopies` removes leftover `host/backup` and `host/backup.partial`, and `DeleteAsync` removes both before the key.
- Produces: `WorkspaceBackups(SandboxSettings settings, VmWorkspaceStore store, string vmFolder, TimeProvider time, Func<string, long> freeBytes, Func<string, string, CancellationToken, Task<bool>> compress, ILogger log)` with `Task<BackupNight> RunNightAsync(DateOnly night, CancellationToken ct)`, `BackupNight? Last` (the newest valid manifest: it parses, its night matches its folder, and every `copied`/`unchanged` entry's archive is there; anything else is not one), and `DateTimeOffset WatchedSince` (the backup directory's creation time, persistent across restarts). `public sealed record BackupNight(DateOnly Night, DateTimeOffset FinishedAt, int Copied, int Unchanged, int Skipped, int Failed)`. The production `compress` runs `/usr/bin/zstd -q -1 -T2 -o <dest>.partial <src>`, fsyncs, renames; restore uses `zstd -d --sparse`.
- `manifest.json`: `{ "night": "2026-11-28", "finishedAt": "...", "entries": [ { "key": "p-…", "kind": "person|room", "id16": "…", "outcome": "copied|unchanged|skipped|failed", "imageBytes": n, "usedBytes": n, "compressedBytes": n, "modified": "..." } ] }`. Keys only (no titles). Only `p-` and `r-` keys. A link that fails falls back to a copy; an earlier night's file is never written to.

- [ ] **Step 1: Failing tests** in `WorkspaceBackupsTests`:
  - `A_night_copies_every_kept_workspace_and_writes_its_manifest_last`: two keys (`p-…`, `r-…`) and a scratch key; after `RunNightAsync`, `<date>/` has two `.img.zst` that `zstd -d` back to the images' bytes, a manifest with two `copied` entries, no scratch, no `host/backup.partial` left; `Last` is the night.
  - `An_unchanged_workspace_is_a_hard_link_to_the_previous_night`: a second night with one image untouched and one rewritten: the untouched entry is `unchanged` and its file has the previous night's inode; the other `copied`.
  - `A_failing_copy_is_recorded_and_the_others_go_on`: the store's double fails one key's freeze: that entry `failed`, the other `copied`, no `.partial` anywhere.
  - `Too_little_room_skips_the_key`: `freeBytes` below 2 × used + floor for one key: `skipped`, nothing copied for it; and a drop below used + floor between the copy and the compression skips it then, the staged copy removed.
  - `A_running_machine_is_never_linked`: a key whose image is unchanged but whose machine is awake is `copied`, not `unchanged`.
  - `The_newest_archive_of_a_key_is_never_pruned`: with `BackupDays = 1` and a key skipped tonight, its archive from three nights ago stays.
  - `Old_nights_go_and_unfinished_ones_are_not_counted`: with `BackupDays = 2`, earlier complete nights and one folder without a manifest: after a night, the two newest complete nights remain (this one included) and the unfinished folder is gone; `Last` ignores it; a leftover `staging/` file and `host/backup.partial` are removed at start.
  - `A_delete_during_compression_does_not_wait`: a compressor that blocks until released; a workspace delete started meanwhile completes before the release, and the night records the key `failed` or its archive, never a half file.
- [ ] **Step 2:** `remote-test-vm.sh <wt> tests/Meshstead.Sandbox.MicroVm.Tests --filter-class "*WorkspaceBackupsTests"` → FAIL (type missing).
- [ ] **Step 3:** Implement. Keys from `store.KeysAsync`; a quarantined key is backed up too (nothing is booted for it).
- [ ] **Step 4:** Same → PASS.
- [ ] **Step 5: KVM row** `a_running_machine_is_backed_up_and_keeps_working` in `VmCheckpointTests`, with a test compressor that copies (zstd is not assumed on the test host; the production compressor is checked at deploy, below): a running person machine writes and syncs a file; `RunNightAsync`; the copy holds the file (debugfs on the copy, as the existing rows read images); then a write on the same VMM (its spawn unchanged in `rig.Launcher.Spawns`) succeeds (the guest was thawed, not replaced). Run with `--filter-method`, PASS. Commit `feat(sandbox): nightly copies of every workspace disk`.

### Task 2: The schedule, the status and the admin line

**Files:**
- Create: `src/Meshstead.Sandbox/BackupScheduler.cs`
- Modify: `src/Meshstead.Sandbox/SandboxHost.cs` (`AddMicroVmRunner` registers it after the runner, so it uses the backend the runner's `StartAsync` made), `src/Meshstead.SandboxProtocol/SandboxContracts.cs` (`SandboxStatus` gains `BackupSummary? Backups = null`), `src/Meshstead.Sandbox/SandboxRunner.cs` (status), `src/Meshstead.Web/Admin/AdminSandbox.cs` (`SandboxView` gains `Backups`, forwarded), `web/src/features/admin/api.ts`, the Admin → Sandbox page, `deploy/compose.yaml` (sandbox: `/etc/localtime:/etc/localtime:ro`, no `TZ` variable: .NET reads the mounted file when `TZ` is unset, and an empty `TZ` would mean UTC; the three settings), `deploy/.env.example`, `deploy/sandbox.Dockerfile` (`zstd`)
- Test: `tests/Meshstead.Sandbox.Tests/BackupSchedulerTests.cs`, a status row where the sandbox's status tests are, the admin page's spec

**Interfaces:**
- Produces: `BackupScheduler.NextRun(DateTimeOffset now, TimeZoneInfo zone, int hour) -> DateTimeOffset`: the next local `hour:30` strictly after `now` that exists in `zone`; an invalid local time (spring forward) moves to the first valid instant after it; an ambiguous one (fall back) takes the first.
- `public sealed record BackupSummary(DateOnly? Night, DateTimeOffset? FinishedAt, int Copied, int Unchanged, int Skipped, int Failed, int Hour)`; `Night` null before any night.
- Warnings, exact copy in Global Constraints, added by the sandbox's status when they apply.

- [ ] **Step 1: Failing tests:** `NextRun` for an ordinary day (02:00 → 03:30 the same day; 04:00 → next day), a spring-forward day in `Europe/London` (no 01:30 when hour is 1: the first valid instant after it), a fall-back day (one run, not two, also when `now` is between the two 01:30s), and a restart after a finished night (no second run that night); the status, through the real `SandboxRunner` with a microVM backend double: with a last night that had one failure, `Warnings` contains `Workspace backups: last night (2026-11-28) 1 failed.`; 37 hours after the last finished night (or after `WatchedSince` when none), the "none has finished" sentence; the admin page shows the admin line exactly for a summary and `none yet (nightly at 03:30)` before any.
- [ ] **Step 2:** Run them (`remote-test.sh` for Sandbox and Web, `pnpm vitest run <spec>`) → FAIL.
- [ ] **Step 3:** Implement. The scheduler sleeps on `TimeProvider` until `NextRun`, runs one night with the service's stopping token, logs the summary line, and repeats; a night that throws is logged and the next one still runs.
- [ ] **Step 4:** Same → PASS; then Sandbox, Web and Vue suites on APPSVR2. At deploy, check in the built container that `TimeZoneInfo.Local` is the host's (the scheduler's start log line names the zone), and run one night by hand (a test-only trigger is not added: set `BackupHour` to the next hour, or wait for 03:30) and decompress one archive with `zstd -d --sparse`, comparing it with the image and its allocated blocks. The admin line shows the time with the sandbox's offset as sent (`FinishedAt` carries it), not the browser's zone. Commit `feat(sandbox): backups run nightly and show on the admin page`.

### Task 3: README and roadmap

**Files:** Modify `README.md` (a "Workspace backups" section: what is copied, when, where, the settings, the disk cost, the 10-minute freeze, that off-site copies are the installer's, and the restore steps), `docs/handoff/roadmap.md` (item 6's T13 line: backups DONE, migration not done by the owner's choice).

- [ ] **Step 1:** Restore steps, exact: from `/srv/porchlight/deploy`, stop the sandbox (`docker compose --project-directory /srv/porchlight/deploy stop sandbox`); find the entry in the night's `manifest.json` by its key (a person's own workspace is `p-<person id>-<agent id>`, a room's `r-<room id>`; the ids are in the app's URLs and on Admin → People and Rooms); as the sandbox account (`sudo -u meshstead-sandbox`, with `zstd` on the host: `sudo apt install zstd`), `zstd -d --sparse -o <k>/<id16>/disks/workspace.img.restore <night>/<id16>.img.zst` then `mv` it over `workspace.img` (never decompress onto `workspace.img`: a redo point may be a hard link to the same file until the next undo renames it); start the sandbox. Say that the workspace's undo points are then newer than its files. The builder checks the exact key format against `Workspaces` before writing it. Commit `docs: workspace backups`.

### Task 4: The history list

**Files:**
- Modify: `src/Meshstead.Web/Chat/CheckpointView.cs` and `src/Meshstead.Web/Chat/WorkspacePanelView.cs` (both gain `string Group`: a stable opaque id of the workspace, the first 16 hex of SHA-256 of its key; the panel keeps its turn `Ref` for file reads), `src/Meshstead.Web/Chat/ListCheckpoints.cs` (an optional `?group=` returns that workspace's newest ten, so the cap applies per workspace), `web/src/features/chat/types.ts`, `web/src/features/chat/components/WorkspaceFilesPanel.vue` (or its body), `web/src/features/chat/components/WorkspaceUndo.vue` (its confirmation moves to a shared composable `useUndoConfirm`), `web/src/features/chat/store.ts` (undo/redo of any checkpoint by turn id, if they take only the newest today)
- Test: the checkpoints endpoint's Web test, `web/tests/WorkspaceFilesPanel.spec.ts` (or the panel's spec), `web/tests/WorkspaceUndo.spec.ts` stays green

**Interfaces:**
- Consumes: `GET /api/threads/{id}/checkpoints` (newest first, at most ten), `undoCheckpoint(threadId, turnId)`, `redoCheckpoint(threadId, turnId)`.
- Produces: `CheckpointView.Group` and `ThreadWorkspaceView.Group` (equal for one workspace); the server filters by group before its ten-newest cut; the panel keeps the selected group (not the turn ref), fetches `?group=` on selection, refresh and after an undo or redo, and drops an answer for a thread, group or request that is no longer current; `useUndoConfirm(threadId, turnId)` returning what the bar and the list both need (open state, the `alsoUndoes` lines and the `otherChanges` count, confirm, cancel), bound to that thread and turn. The store's `undo(c)`/`redo(c)` already take any checkpoint. History entries use a date-aware label ("Today 14:02", "Yesterday 09:15", "26 Nov 14:02"). A failed undo or redo shows its sentence in the panel.

- [ ] **Step 1: Failing tests:** the endpoint: two workspaces' checkpoints in one thread carry two different `group` values, each equal to that workspace's `group` in the thread's workspaces list, and `?group=A` returns A's points even when B has ten newer. The panel (store seeded with the active thread): with three checkpoints in workspace A and one in B, picking A shows three entries (agent, time, file count when known, `Undone` when undone), newest first; Undo on the oldest asks for confirmation naming the two later turns, and confirming posts `/api/threads/{id}/checkpoints/{oldest}/undo`; Redo shows on an undone entry the server marks `canRedo`; a failed undo shows its sentence; no checkpoints shows the empty sentence exactly.
- [ ] **Step 2:** Run (`remote-test.sh` Web filter, `pnpm vitest run` the specs) → FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Same → PASS; full Web and Vue suites and `pnpm typecheck` on APPSVR2. Commit `feat(web): a history list of undo points in the files panel`.

## Codex review (2026-11-28) and rulings

1, 3, 6. Calling `FrozenCopyAsync` inside the locks deadlocks; holding them through compression times out stop, delete, undo and redo; `host/backup.partial` blocks a delete after a crash: taken. The locks cover the copy and a rename into `staging/` only; compression runs unlocked; the sweep removes `host/backup.partial`; unfinished nights and `staging/` are cleaned at the backup service's start.
2. The raw copy and the archive coexist: taken (2 × used + floor before the copy, used + floor again before compression).
4. The freeze bound: `FrozenCopyAsync`'s freeze, thaw-in-`finally` and kill-on-failed-thaw rules are undo's, unchanged and tested there; not adding a separate watchdog. Cost if wrong: a disk stall during the copy holds a guest frozen past 10 minutes, as it would an undo past 30 s.
5. A running guest's image can lag: taken (links only for an asleep key; ownership and disk re-checked under the locks; size and time recorded at copy time).
7. A custom directory is unwired: taken by dropping the setting (fixed `<VmFolder>/backups`, a change from the spec's Goal 2).
8. A PATH stub cannot replace `/usr/bin/zstd`; no zstd on the test host; `--sparse` belongs to decompression; threads: taken (injected compressor; `-T2`; `--sparse` on restore).
9. The KVM row could pass on a new VMM: taken (same spawn, a write after).
10. Wiring: taken (registered after the runner; real-runner status test; no fallback on bad backup settings).
11. Time zone: taken (mount only, no `TZ`; fall-back and restart cases; `WatchedSince` persistent).
12. Restore lookup: taken (key formats and where the ids are; host zstd; working directory; the redo-link claim corrected).
13. The picker's ref is a turn and moves: taken (a stable `group`; the cap per workspace).
14. Panel test realism: taken. 15. `kind` and date-aware labels: taken.

Round 2 (2026-11-28): 1. Disk: taken as a 2.2× / 1.1× budget with a recheck after the copy and ENOSPC handling; other workspaces allocating during a copy is accepted (the same exposure undo has). 2. A long copy holds the key's locks, so a stop, delete, undo or redo of that key at that moment can fail its gate wait and is retried by the person; accepted for a nightly job at 03:30, and the README says so; freeze rules stay undo's. 3. Reuse decided under the locks inside `BackupCopyAsync`: taken. 4. One explicit name (`host/backup`), swept and removed by delete; folder fsync; manifests validated: taken. 5. Skips warn; a key's newest archive is never pruned: taken. 6. The panel keeps the group, refetches by group, drops stale answers; the server filters before the cut: taken. Minor follow-ons: backup ranges only in `MicroVmSettingsCheck`, never in the doctor's `Problems` (a bad value stops the start rather than falling back); the README spells the key format from `WorkspaceKey.cs`; restored content is read with debugfs on the cleanly frozen copy (a ruling: an ext4 image frozen and synced is read correctly on the host).
