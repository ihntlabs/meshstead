# Workspace Backups and History List (T13) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Every night the sandbox keeps a compressed, consistent copy of every person's and room's workspace disk on this machine, and the files panel lists a chat's undo points so any of them can be undone or redone.

**Architecture:** In the sandbox service (microVM backend only), a `BackupScheduler` (a `BackgroundService` like `IdleReaper`) runs a night at `BackupHour:30` local time. `WorkspaceBackups.RunNightAsync` walks the store's keys and, per key, takes undo's frozen copy into the key's `host/` folder and compresses it with `zstd` into `<BackupDirectory>/<date>/`, all under the key's gate; unchanged images are hard-linked to the previous night. A `BackupSummary` rides on the sandbox status to the Admin → Sandbox page. In the web app, `CheckpointView` gains its workspace reference and the files panel gets a History section built on the store's existing undo/redo actions.

**Tech Stack:** .NET 10 (xUnit v3 + Shouldly), zstd, Docker Compose, Vue 3 + vitest.

**Spec:** `docs/superpowers/specs/2026-11-28-workspace-backups-and-history-design.md` (approved by the owner 2026-11-28).

## Global Constraints

- Settings (`SandboxSettings`, compose `Sandbox__…` from `.env`): `BackupHour` 3 (0-23; `MESHSTEAD_WORKSPACE_BACKUP_HOUR`), `BackupSeconds` 600 (`MESHSTEAD_WORKSPACE_BACKUP_SECONDS`), `BackupDays` 14 (1-365; `MESHSTEAD_BACKUP_DAYS`, the database's), `BackupDirectory` default `<VmDirectory>/backups`. A value out of range stops the start with a sentence (`MicroVmSettingsCheck`).
- Night folder `YYYY-MM-DD/` (the local date the night started), mode 0700; per key `<id16>.img.zst`; `manifest.json` written last. Folders and files of the backup directory are the sandbox account's, 0700/0600.
- Copies hold the key's gate from the frozen copy to the end of compression; the uncompressed copy is `host/backup.partial` (the startup sweep removes `*.partial`). A guest is never left frozen; undo's own limit (`CheckpointSeconds`) is unchanged.
- Before each key: free bytes ≥ the image's used bytes (`st_blocks × 512`) + the store's floor, else the key is `skipped` (no copy).
- Exact copy, warnings (in `SandboxStatus.Warnings`): `Workspace backups: last night ({date}) {n} failed.` and `Workspace backups: none has finished since {time}.` (36 hours since the last finished night, or since the service started when none ever did). Admin line: `Workspace backups: {date} {HH:mm}, {copied} copied, {unchanged} unchanged, {skipped} skipped, {failed} failed.` and, before any night, `Workspace backups: none yet (nightly at {HH}:30).`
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
- Modify: `src/Meshstead.Sandbox.MicroVm/VmWorkspaceStore.cs` (a gated copy-and-consume next to `FrozenCopyAsync`), `src/Meshstead.Sandbox.MicroVm/MicroVmBackend.cs` (exposes `Backups`), `src/Meshstead.Sandbox.Abstractions/SandboxSettings.cs`, `src/Meshstead.Sandbox/SandboxHost.cs` (`MicroVmSettingsCheck` ranges), `deploy/sandbox.Dockerfile` (`zstd` beside `e2fsprogs`)
- Test: `tests/Meshstead.Sandbox.MicroVm.Tests/WorkspaceBackupsTests.cs` (non-KVM, the store's existing test doubles as `VmCheckpointTests` use them), one KVM row in `VmCheckpointTests.cs`

**Interfaces:**
- Produces: `VmWorkspaceStore.BackupCopyAsync(string key, Func<string, CancellationToken, Task> consume, TimeSpan limit, CancellationToken ct) -> Task<SnapshotOutcome>`: under the key's hold and gate, `FrozenCopyAsync` to `host/backup.partial`, then `consume(path)`, then deletes the file; any failure deletes it.
- Produces: `WorkspaceBackups(SandboxSettings settings, VmWorkspaceStore store, string vmDirectory, TimeProvider time, Func<string, long> freeBytes, ILogger log)` with `Task<BackupNight> RunNightAsync(DateOnly night, CancellationToken ct)` and `BackupNight? Last` (read from the newest complete manifest at start). `public sealed record BackupNight(DateOnly Night, DateTimeOffset FinishedAt, int Copied, int Unchanged, int Skipped, int Failed)`.
- `manifest.json`: `{ "night": "2026-11-28", "finishedAt": "...", "entries": [ { "key": "p-…", "id16": "…", "outcome": "copied|unchanged|skipped|failed", "imageBytes": n, "usedBytes": n, "compressedBytes": n, "modified": "..." } ] }`. Keys only (no titles). Only `p-` and `r-` keys.
- Compression: `/usr/bin/zstd -q -1 -T0 --sparse -o <night>/<id16>.img.zst.partial <copy>`, then rename (absolute path, as the store runs `cp`).

- [ ] **Step 1: Failing tests** in `WorkspaceBackupsTests`:
  - `A_night_copies_every_kept_workspace_and_writes_its_manifest_last`: two keys (`p-…`, `r-…`) and a scratch key; after `RunNightAsync`, `<date>/` has two `.img.zst` that `zstd -d` back to the images' bytes, a manifest with two `copied` entries, no scratch, no `host/backup.partial` left; `Last` is the night.
  - `An_unchanged_workspace_is_a_hard_link_to_the_previous_night`: a second night with one image untouched and one rewritten: the untouched entry is `unchanged` and its file has the previous night's inode; the other `copied`.
  - `A_failing_copy_is_recorded_and_the_others_go_on`: the store's double fails one key's freeze: that entry `failed`, the other `copied`, no `.partial` anywhere.
  - `Too_little_room_skips_the_key`: `freeBytes` below used + floor for one key: `skipped`, nothing copied for it.
  - `Old_nights_go_and_unfinished_ones_are_not_counted`: with `BackupDays = 2` and folders for four earlier nights (one without a manifest), after a night only the two newest complete nights and this one remain; `Last` ignores the folder without a manifest.
  - `A_delete_during_compression_waits_and_then_succeeds`: a `zstd` stand-in that blocks until released; a workspace delete started meanwhile does not finish until release, then succeeds.
- [ ] **Step 2:** `remote-test-vm.sh <wt> tests/Meshstead.Sandbox.MicroVm.Tests --filter-class "*WorkspaceBackupsTests"` → FAIL (type missing).
- [ ] **Step 3:** Implement. Keys from `store.KeysAsync`; a quarantined key is backed up too (nothing is booted for it).
- [ ] **Step 4:** Same → PASS.
- [ ] **Step 5: KVM row** `a_running_machine_is_backed_up_and_keeps_working` in `VmCheckpointTests`: a running person machine writes a file; `RunNightAsync`; the decompressed image holds the file (debugfs, as the existing rows read images); a command right after the night runs (the guest was thawed). Run with `--filter-method`, PASS. Commit `feat(sandbox): nightly copies of every workspace disk`.

### Task 2: The schedule, the status and the admin line

**Files:**
- Create: `src/Meshstead.Sandbox/BackupScheduler.cs`
- Modify: `src/Meshstead.Sandbox/SandboxHost.cs` (`AddMicroVmRunner` registers it), `src/Meshstead.SandboxProtocol/SandboxContracts.cs` (`SandboxStatus` gains `BackupSummary? Backups = null`), `src/Meshstead.Sandbox/SandboxRunner.cs` (status), `src/Meshstead.Web/Admin/AdminSandbox.cs` (`SandboxView` gains `Backups`), `web/src/features/admin/api.ts`, the Admin → Sandbox page (`web/src/features/admin/pages/SandboxPage.vue` or the page that shows `isolation`), `deploy/compose.yaml` (sandbox: `/etc/localtime:/etc/localtime:ro`, the three settings), `deploy/.env.example`
- Test: `tests/Meshstead.Sandbox.Tests/BackupSchedulerTests.cs`, a status row where the sandbox's status tests are, the admin page's spec

**Interfaces:**
- Produces: `BackupScheduler.NextRun(DateTimeOffset now, TimeZoneInfo zone, int hour) -> DateTimeOffset`: the next local `hour:30` strictly after `now` that exists in `zone`; an invalid local time (spring forward) moves to the first valid instant after it; an ambiguous one (fall back) takes the first.
- `public sealed record BackupSummary(DateOnly? Night, DateTimeOffset? FinishedAt, int Copied, int Unchanged, int Skipped, int Failed, int Hour)`; `Night` null before any night.
- Warnings, exact copy in Global Constraints, added by the sandbox's status when they apply.

- [ ] **Step 1: Failing tests:** `NextRun` for an ordinary day (02:00 → 03:30 the same day; 04:00 → next day), a spring-forward day in `Europe/London` (no 01:30 when hour is 1: the first valid instant after it), a fall-back day (one run, not two); the status: with a last night that had one failure, `Warnings` contains `Workspace backups: last night (2026-11-28) 1 failed.`; 37 hours after the last finished night, the "none has finished" sentence; the admin page shows the admin line exactly for a summary and `none yet (nightly at 03:30)` before any.
- [ ] **Step 2:** Run them (`remote-test.sh` for Sandbox and Web, `pnpm vitest run <spec>`) → FAIL.
- [ ] **Step 3:** Implement. The scheduler sleeps on `TimeProvider` until `NextRun`, runs one night with the service's stopping token, logs the summary line, and repeats; a night that throws is logged and the next one still runs.
- [ ] **Step 4:** Same → PASS; then Sandbox, Web and Vue suites on APPSVR2. Commit `feat(sandbox): backups run nightly and show on the admin page`.

### Task 3: README and roadmap

**Files:** Modify `README.md` (a "Workspace backups" section: what is copied, when, where, the settings, the disk cost, the 10-minute freeze, that off-site copies are the installer's, and the restore steps), `docs/handoff/roadmap.md` (item 6's T13 line: backups DONE, migration not done by the owner's choice).

- [ ] **Step 1:** Restore steps, exact: stop the sandbox (`docker compose --project-directory /srv/porchlight/deploy stop sandbox`); find the id16 (the night's `manifest.json` lists each key; a chat's key is in the sandbox log line `workspace … for thread …` or Admin → Sandbox); as the sandbox account, `zstd -d -o <k>/<id16>/disks/workspace.img.restore <night>/<id16>.img.zst` then `mv <…>.restore <…>/workspace.img` (never decompress onto `workspace.img`: after an undo, the redo point is a hard link to it); start the sandbox. Say that the workspace's undo points are then newer than its files. Commit `docs: workspace backups`.

### Task 4: The history list

**Files:**
- Modify: `src/Meshstead.Web/Chat/CheckpointView.cs` (gains `string Workspace`, the same reference `ListThreadWorkspaces` gives that workspace), `src/Meshstead.Web/Chat/ListCheckpoints.cs`, `web/src/features/chat/types.ts`, `web/src/features/chat/components/WorkspaceFilesPanel.vue` (or its body), `web/src/features/chat/components/WorkspaceUndo.vue` (its confirmation moves to a shared composable `useUndoConfirm`), `web/src/features/chat/store.ts` (undo/redo of any checkpoint by turn id, if they take only the newest today)
- Test: the checkpoints endpoint's Web test, `web/tests/WorkspaceFilesPanel.spec.ts` (or the panel's spec), `web/tests/WorkspaceUndo.spec.ts` stays green

**Interfaces:**
- Consumes: `GET /api/threads/{id}/checkpoints` (newest first, at most ten), `undoCheckpoint(threadId, turnId)`, `redoCheckpoint(threadId, turnId)`.
- Produces: `CheckpointView.Workspace` (string, the panel's `ThreadWorkspaceView.Ref` for that checkpoint's workspace); `useUndoConfirm()` returning what the bar and the list both need (open state, the `alsoUndoes` lines, confirm, cancel).

- [ ] **Step 1: Failing tests:** the endpoint: two workspaces' checkpoints in one thread carry two different `workspace` values, each equal to that workspace's `ref` in the thread's workspaces list. The panel: with three checkpoints in workspace A and one in B, picking A shows three entries (agent, time, file count when known, `Undone` when undone), newest first; Undo on the oldest asks for confirmation naming the two later turns, and confirming posts `/api/threads/{id}/checkpoints/{oldest}/undo`; Redo shows on an undone entry; no checkpoints shows the empty sentence exactly.
- [ ] **Step 2:** Run (`remote-test.sh` Web filter, `pnpm vitest run` the specs) → FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Same → PASS; full Web and Vue suites and `pnpm typecheck` on APPSVR2. Commit `feat(web): a history list of undo points in the files panel`.
