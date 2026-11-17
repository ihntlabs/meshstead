# Meshstead: workspace undo that scales (design)

**Owner (Jeff, 2026-11-16):** "I think we should take a hard look at that. A large development workspace would be
growing exponentially." (About the sandbox's tar checkpoints.) Facts below are read from `origin/dev` 96dd19b and,
for APPSVR2, from read-only `ssh` (sizes and filesystem types only; no workspace contents).

## What a person will be able to do

- **Undo any recent reply that changed files**, not only the newest: each such reply carries *Undo this reply*, with
  the files it changed listed, and the later replies an undo would take with it named first (as today).
- **Undo works on a 10 GB project as well as on a notes folder.** Each undo point costs about what the reply
  changed, not a whole new copy of the workspace, and putting files back touches only the files that differ.
- **Never a silent "no undo".** When an undo point can't be made, the reply says so in one calm line. In a dev
  workspace the person is asked first: carry on without undo, or stop.
- **A known ceiling on disk.** Undo for a workspace uses at most as much space again as the workspace itself; the
  oldest undo points go first, and the list says how far back undo reaches.

## Today (verified)

- Each turn's first change takes a **whole** `tar -cpzf` of `/workspace` into `/checkpoints/<id>.tar.gz` in the
  workspace's own checkpoint volume, which only a helper container mounts (`Checkpoints.cs` 59–71, `HelperFlags.cs`).
  It is tar and not a shadow git store because a workspace's own git repos would be stored as links (`Checkpoints.cs`
  22–23). Both `run_command` (`CommandRun.cs` 142) and `write_file` (`FileTools.cs` 242) take one.
- **Retention is by count and age only:** after a snapshot the newest 10 `*.tar.gz` are kept and any older than 7
  days dropped (`KeepCheckpoints` 10, `CheckpointDays` 7, script lines 66–69). The count includes the `undo-…`
  copies a restore writes. No size limit, per workspace or overall.
- **The snapshot has 30 s** (`CheckpointSeconds`), less whatever of the request is left: a `write_file` request has
  20 + 15 s in all (`SandboxApi.cs` `FileBudget`). The helper has the workspace's 1 CPU (`HelperFlags.cs`).
  Measured on the laptop, one core: `tar -cpzf` of a real `node_modules` (440 MB, 35,726 entries) took 14.8 s and
  made 79 MB (5.6 : 1). So about **0.9 GB of such files is the most that fits in 30 s.**
- **Past that, undo silently disappears.** The snapshot fails, the command still runs (`Checkpoints.cs` 92), the model
  alone is told "[No undo point could be made for this turn.]" (`CommandRun.cs` 213), the record becomes
  `UndoPoint.None`, `CheckpointView` sets neither `CanUndo` nor `WhyNot`, and `WorkspaceUndo.vue` then shows nothing.
- **Restore** removes the container (ending what runs in it), saves the present state as a second whole tar
  (`undo-<id>`, for Redo), then `find /workspace -mindepth 1 -delete` and unpacks (`Checkpoints.cs` 74–78). Each step
  has 75 s (`RestoreStepTimeout`); running out mid-unpack leaves the workspace half restored.
- **The UI offers only the newest checkpoint** of a chat (`WorkspaceUndo.vue` 12), though 10 are kept and the API can
  undo an older one. A workspace is per person per agent across all their chats, or the room's.
- **"Did this turn change files"** is a separate walk: a hash of every entry's type, size, times, mode and path,
  skipped past 200,000 entries or 10 s (`Fingerprints.cs`, `SandboxLimits`); past those the card says "ran commands".
- The nightly backup skips checkpoint volumes (`deploy/backup-workspaces.sh` 30).
- **APPSVR2:** Podman 5.7.0; volumes live under `/home/meshstead-sandbox/.local/share/containers/storage/volumes` on
  `/dev/nvme0n1p2`, **ext4** (no reflink), the root filesystem, 75 % used: undo shares a disk with Postgres. The
  dedicated sandbox filesystem the dev-workspaces design asks for (§4) is not made yet. The largest checkpoint volume
  holds 32 KB: test leftovers, nothing real.

## The problems, plainly

1. **Growth.** Every changing turn stores a full compressed copy: up to 10 × the compressed workspace per workspace,
   plus Redo copies. At 5.6 : 1 that is ~180 MB for a 100 MB workspace, ~3.6 GB for 2 GB, ~18 GB for 10 GB, times
   every workspace, on the disk Postgres uses. Today the 30 s limit hides this by failing first: **raising the
   limit to fix problem 2 would release problem 1.**
2. **Undo quietly vanishes exactly where it matters.** Past ~0.9 GB the snapshot fails and nobody sees it. Restores
   of what did fit can run out of their 75 s and half restore.
3. **No file-level view.** Nobody can see what a reply changed, or get one file back.
4. **Regenerable trees are copied every time** (`node_modules`, `target`, `bin`/`obj`, `.venv`, build output).
5. **Restore is empty-then-unpack:** every file is rewritten, servers and open files lose everything at once, and
   there is a window where the workspace is half there.

## Options

Sizes at the measured 5.6 : 1 (est. where marked); "changes" = compressed size of what the reply changed.

| | Person gets | 100 MB / 2 GB / 10 GB | Host needs | Nested `.git` | Restore | Failure | Build + review | Isolation |
|---|---|---|---|---|---|---|---|---|
| **a** tar + exclusions + size cap + loud line | today's undo, said when absent | 10 × ~18 MB / ~360 MB / ~1.8 GB of non-excluded; large trees still fail | nothing | full | full rewrite | loud, still fails big | small | unchanged |
| **b** overlay layers per turn | free diff, instant undo | changes only | rootless overlay; container re-mounted every turn | full | instant | stacked layers need squashing | large, fragile | needs remount per turn: servers restart each reply |
| **c** copy-on-write (reflink, ZFS, LVM thin) | fast snapshots | changed blocks only | XFS/btrfs/ZFS; **APPSVR2 is ext4**: falls back to full copies | full | fast | host-specific | medium + probes | ok (reflink) / root helper (ZFS, LVM) |
| **d** dedup store (restic) in the helper | per-file view and restore, diff | ~18 MB / ~360 MB / ~1.8 GB once (est.), then changes | none (one static binary in the image) | full, as plain files | changed files only | rerun finishes it | medium | unchanged |
| **e** shadow git + nested-repo workaround | diff, per-file | base + whole changed files | none | only by renaming `.git` dirs mid-snapshot, or git refuses | changed files | fragile around repos, LFS, attributes | medium, hard to trust | unchanged |
| **f** agent's git + cheap scratch store | git history for repos | repo: free; scratch: one of the above | none | n/a | `git` | agent can rewrite or delete its own history | two concepts to explain | breaks "nothing an agent runs can alter a checkpoint" |

Against the four floors (nothing an agent runs can read, change or delete an undo point; no new network; fixed helper
commands; the service opens no workspace file): **a**, **c** (reflink) and **d** keep all four as they are. **b**
needs the workspace container's mounts changed every turn or a mount inside it (a capability the seal drops). **e**
has git read agent-written `.gitattributes` while snapshotting. **f** gives up the first floor.

## Recommendation: (d), a deduplicating store, after a small loud-and-capped tar slice

**One undo store per workspace: a restic repository in the checkpoint volume**, run only by the helper, with the
helper's existing three access levels. Restic is one static Go binary (Debian trixie, the runtime image's base,
ships 0.18.0), stores files in content-defined, compressed, deduplicated chunks, and keeps git repos as the plain
files they are.

- **Undo point** = `restic backup /workspace --host ws --tag <checkpoint id>` (Snapshot access: workspace
  read-only, store writable). Unchanged files cost a metadata check; changed files cost their changed chunks.
- **Redo copy** = the same, tagged `undo-<id>`: an incremental snapshot, not a second full tar.
- **Restore** = `restic restore <snapshot> --target /workspace --delete --overwrite if-changed --no-lock` (Restore
  access: store read-only). Only differing files are rewritten; files not in the snapshot are removed. A restore cut
  short is finished by running it again, so "half restored" stops being a dead end.
- **Diff** = `restic diff <undo point> <after>`: the changed-file list, from the store, through the helper.
- **Retention** = `restic forget` of snapshots past the policy below, then `restic prune` when over the cap or once a
  day while the workspace is idle, each under its own bound; a prune that doesn't finish is retried later.
- The repository password is a fixed constant: encryption adds nothing here; the boundary is the volume. No cache
  (`--no-cache`: the helper's root is read-only). The service already runs one helper at a time per workspace, so
  restic's own locks are cleared at the start of each step (`unlock --remove-all`) and skipped on read-only steps.

**Why not (a) alone:** it fixes the silence and caps the disk, but a 10 GB project still gets one or two whole
copies, still fails on big trees, and still restores by rewriting everything. **Why not (c):** APPSVR2 and most
self-hosters are on ext4; a public product can't make undo depend on the filesystem. It stays a possible later
speed-up. **Why not (b), (e), (f):** above.

## Decided (default; Jeff can override)

1. **The line when there is no undo.** Scratch workspace: the reply runs, and its card says one of: "No undo for this
   reply: the workspace was too big to save in time." / "No undo for this reply: it couldn't be saved." Dev
   workspace: before the first change runs, an approval-style card asks the person whose turn it is: *Carry on
   without undo* or *Stop*. Unanswered, it stops. The model is still told, as today.
2. **Size-based retention.** Undo space per workspace = as much again as the workspace's own size, at least 1 GiB
   (an admin setting with a ceiling, on the admin Sandbox page). Count and age stay as outer bounds: 7 days, 20
   points (raised from 10, since points are now cheap).
3. **At the cap**, the oldest undo points go first. The newest undo point and the newest Redo copy are never
   dropped by the cap. The list ends with "Undo goes back to 3:12 pm." No per-org total in this design: per-workspace
   caps plus the dedicated sandbox filesystem bound it.
4. **"Undo" becomes "Undo this reply"**, on each changing reply in the chat, not only the newest; it opens the
   existing confirm, which gains "Files changed: …" (first 20 paths, then "and N more"). The paths are workspace
   content, so they are shown only to people who may see that workspace's files, by the same rule as a file listing.
5. **Regenerable trees.** Directories that mark themselves as caches (`CACHEDIR.TAG`: Cargo's `target`, many tool
   caches) are left out of undo points and **removed** by a restore (`--delete` sees they aren't in the snapshot),
   so stale build output can never pass for fresh after an undo. Everything else, `node_modules` and `.venv`
   included, is kept (see question 1).
6. **Servers and service data (dev workspaces).** A restore still stops the container first; declared servers
   relaunch after it, as dev-workspaces §8 says. Declared services' data (`/workspace/.services/*`, e.g. Postgres) is
   left out of undo points and out of the restore (an excluded path isn't deleted), because a copy taken while a
   database runs isn't safe to put back. The confirm says so: "Files go back; the database in .services does not."
7. **Take the next undo point ahead (milestone 3).** When a reply that changed files ends and the workspace is
   quiet, the helper takes a snapshot then. The next reply's undo point is then a near-instant top-up, and that
   snapshot is also what "files changed" diffs against. A big `git clone` costs its time after the reply, not
   before the next.
8. **Backup.** Unchanged: the nightly script keeps skipping checkpoint volumes; undo history is not a backup.
9. **Migration.** On the upgrade that brings the store, existing `.tar.gz` checkpoints are deleted (APPSVR2's are
   test leftovers of 32 KB at most) and their records answer "That undo point is no longer kept." No dual path.
10. **Supply chain.** restic from Debian's trixie package in the runtime image, version recorded in the image's
    report; the helper keeps no network, so restic never reaches anything.

## Prove first (before milestone 2; throwaway prefix on APPSVR2, never the running stack)

| # | Claim | How | If false |
|---|---|---|---|
| P1 | A sealed helper (0:0 in the user namespace, four caps, read-only root, no network) can back up and restore owners, modes, times, symlinks, hard links | restic 0.18 against a workspace with 10001 files mode 000, a symlink, a hard link | add the needed flag, or keep tar for that case |
| P2 | Incremental backup of a 10 GB, 200,000-file tree with 5 changed files fits well inside 30 s on 1 CPU; first backup time measured | time both; also memory against the 1 GB limit | lower the on-path share and rely on 7 (take ahead) |
| P3 | `restore --delete --overwrite if-changed` rewrites only differing files, replaces a planted symlink instead of writing through it, deletes `CACHEDIR.TAG` dirs, leaves an `--exclude`d `.services` alone, and a rerun finishes a cut-short restore | plant each case, kill a restore midway, rerun | restore into an empty `/workspace` as today (keeps every other gain) |
| P4 | A backup or prune killed at its bound leaves the repository usable | SIGKILL each mid-run, then `restic check` | run prune only while idle, with `check` after |
| P5 | Snapshot tree ids are equal for an untouched workspace read in between (atime) | backup, `cat` files, backup again | keep the fingerprint (see deletions) |

## Acceptance scenarios

- **10 GB node project** (`node_modules` 2 GB, `.git` 3 GB): a reply editing 3 files gets *Undo this reply* listing
  those 3; its undo point adds well under 50 MB; undoing it rewrites 3 files and finishes in seconds; `npm run dev`
  relaunches and works without a reinstall.
- **50 MB notes folder:** behaves as today, faster; 20 replies deep, undo space stays under the 1 GiB floor.
- **Two replies in a row, undo the first:** the first reply's *Undo this reply* names the second as also undone;
  after it both read undone, and Redo on the first brings both back.
- **Restore while a dev server runs:** the server stops, the files go back, the server relaunches with its log, and
  `.services/postgres` is untouched and Postgres starts.
- **A workspace at its cap:** the next reply's undo point is made; the oldest go; the list's last line moves later;
  the newest undo point and its Redo are never the ones dropped.
- **No undo possible:** scratch: the reply runs and its card says why; dev: the person chooses before anything runs.

## Milestones (smallest first)

1. **Loud and capped, still tar** (small; fixes the silence now and stops unbounded growth). `CheckpointState.Failed`
   carries a reason (too big in time / couldn't save); `CheckpointView` sets `WhyNot` for `UndoPoint.None`, which
   the card already shows; the snapshot script prunes by bytes against the cap (workspace size from `du` in the same
   helper), sparing the newest point and the newest `undo-` copy.
2. **The restic store** (after P1–P4): undo point, Redo copy, restore and delete through restic; tar scripts go;
   old checkpoints deleted on upgrade.
3. **Undo this reply + files changed + take ahead:** per-reply undo in the chat, the diff list, the turn-end snapshot.
4. **With dev workspaces:** the carry-on-or-stop card, `.services` excluded, servers relaunch after restore.

## Deferred

- Restore one file from an undo point ("get this file back"): the store supports it; a UI later.
- Reflink fast path on XFS/btrfs sandbox filesystems: only if P2's numbers disappoint.
- A per-org total for undo space: only if per-workspace caps prove not enough.
- Nightly backups as restic snapshots (deduplicated nightlies): a separate backup design.
- Remote boxes keep "no undo; undo there is git" (reach-a §1).

## Questions for Jeff

1. **Should undo put back dependency folders** (`node_modules`, `.venv`)? Default here: **yes**, reversing
   dev-workspaces settled point 5 ("checkpoints do not carry dependency directories"). That rule existed to stop
   whole copies of `node_modules`; with deduplication an unchanged one costs nothing, undo then leaves a project
   that runs, and undo stays a full remedy for a planted package (the egress design leans on undo for that). No:
   they are left out, and after an undo the agent is told to reinstall.
2. **Is "undo uses at most as much space again as the workspace" the right ceiling?** A 10 GB project could then hold
   up to 10 GB of undo on APPSVR2's shared disk until the dedicated sandbox filesystem exists. The alternative is a
   fixed per-workspace number (say 5 GiB).

## What can we delete?

- With milestone 2: both tar scripts, the `.partial` handling, the snapshot's 15 s wait-then-snapshot-anyway
  (`CreatedWhileBusy` stays only if P2 shows on-path snapshots still need it), and the two-step "copy then empty then
  unpack" restore with its two half-restored messages (a rerun finishes either).
- With milestone 3, if P5 holds: the fingerprint (`Fingerprints.cs`, its 200,000-entry and 10 s limits, and the
  request-clock pause in `PodmanSandboxRunner`): "did this reply change files" becomes "is the after-snapshot's tree
  the undo point's tree", with no entry limit.
- The count-based `KeepCheckpoints` as the main rule (it becomes an outer bound), and the UI's newest-only card.
- Not added: overlay layers, a root helper, a shadow git store, per-org quotas, or any new network path.
