# Meshstead: workspace undo that scales (design)

**Owner (Jeff, 2026-11-16):** "I think we should take a hard look at that. A large development workspace would be
growing exponentially." (About the sandbox's tar checkpoints.) Facts below are read from `origin/dev` 96dd19b and,
for APPSVR2, from read-only `ssh` (sizes and filesystem types only; no workspace contents). Revision 2: review 1
(`2026-11-16-workspace-undo-design-review-1.md`) applied, with the owner defaults the coordinator recorded.

## What a person will be able to do

- **Never a silent "no undo"** (milestone 1). When an undo point can't be made, the reply's card says so in one calm
  line, with the reason. In a dev workspace the person is asked first: carry on without undo, or stop.
- **A known disk footprint** (milestone 1). Undo for a workspace aims to use no more space again than the workspace
  itself, and never writes when the disk is nearly full, so undo can't take Postgres down.
- **Undo that works on a 10 GB project as well as on a notes folder** (milestone 2). Each undo point costs about
  what the reply changed, not a whole copy, and putting files back rewrites only the files that differ.
- Undo still offers the newest change in the chat, as today (`WorkspaceUndo.vue` 12); going back further is deferred.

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
- **The UI offers only the newest checkpoint** of a chat, though 10 are kept and the API can undo an older one. A
  workspace is per person per agent across all their chats, or the room's.
- **"Did this turn change files"** is a separate walk: a hash of every entry's type, size, times, mode and path,
  skipped past 200,000 entries or 10 s (`Fingerprints.cs`, `SandboxLimits`); past those the card says "ran commands".
- Deleting a workspace removes both its volumes (`PodmanSandboxRunner.cs` 250–262); deleting a chat removes its
  turns' archives by name (`Checkpoints.DeleteAsync`). The nightly backup skips checkpoint volumes
  (`deploy/backup-workspaces.sh` 30).
- **APPSVR2:** Podman 5.7.0; volumes live under `/home/meshstead-sandbox/.local/share/containers/storage/volumes` on
  `/dev/nvme0n1p2`, **ext4** (no reflink), the root filesystem, 75 % used: undo shares a disk with Postgres. The
  dedicated sandbox filesystem the dev-workspaces design asks for (§4) is not made yet. The largest checkpoint volume
  holds 32 KB: test leftovers, nothing real.

## The problems, plainly

1. **Growth.** Linear, not exponential, but large: every changing turn stores a full compressed copy, up to 10 × the
   compressed workspace per workspace plus Redo copies. At 5.6 : 1 that is ~180 MB for a 100 MB workspace, ~3.6 GB
   for 2 GB, ~18 GB for 10 GB, times every workspace, on the disk Postgres uses. Today the 30 s limit hides this by
   failing first: **raising the limit to fix problem 2 would release problem 1.**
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
| **d** dedup store (restic) in the helper | per-file view and restore, diff | ~18 MB / ~360 MB / ~1.8 GB once (est.), then changes | none (one static binary in the image) | full, as plain files | reads the workspace once, rewrites what differs | loud; see "a damaged store" | medium | unchanged |
| **e** shadow git + nested-repo workaround | diff, per-file | base + whole changed files | none | only by renaming `.git` dirs mid-snapshot, or git refuses | changed files | fragile around repos, LFS, attributes | medium, hard to trust | unchanged |
| **f** agent's git + cheap scratch store | git history for repos | repo: free; scratch: one of the above | none | n/a | `git` | agent can rewrite or delete its own history | two concepts to explain | breaks "nothing an agent runs can alter a checkpoint" |

Against the four floors (nothing an agent runs can read, change or delete an undo point; no new network; fixed helper
commands; the service opens no workspace file): **a**, **c** (reflink) and **d** keep all four as they are. **b**
needs the workspace container's mounts changed every turn or a mount inside it (a capability the seal drops). **e**
has git read agent-written `.gitattributes` while snapshotting. **f** gives up the first floor. Any exclusion the
workspace's own content can switch on (option a's lists, `CACHEDIR.TAG`) breaks undo as the egress design's remedy
for planted files, and with `restore --delete` it would make an undo delete real files.

## Recommendation: a loud, capped tar slice now; then (d), a deduplicating store

**Milestone 1 answers the worry today** without a new mechanism: every missing undo point is said, and retention is
by bytes with a hard free-space floor. **Milestone 2 replaces tar with one restic repository per workspace** in the
checkpoint volume, run only by the helper with its existing three access levels. Restic is one static Go binary
(Debian trixie, the runtime image's base, ships 0.18.0); it stores files in content-defined, compressed,
deduplicated chunks and keeps git repos as the plain files they are. The helper's commands (fixed text, ids checked):

- **Undo point:** `restic backup /workspace --exclude /workspace/.services --host ws --tag <checkpoint id> --json`
  (Snapshot access: workspace read-only, store writable). Everything else is kept, `node_modules`, `.venv` and
  `target` included: an unchanged tree costs a metadata check, a churning one only shortens how far back undo
  reaches. The `--json` summary gives the workspace's size, so no second walk. **Exit 3** (some files could not be
  read, and restic still wrote a snapshot) is `Failed`, and that snapshot is forgotten at once: restoring it with
  `--delete` would delete the files it missed. This is stricter than tar's tolerated exit 1 today.
- **Redo copy:** the same, tagged `undo-<id>`: an incremental snapshot, not a second full tar.
- **Restore:** `restic restore <snapshot>:/workspace --target /workspace --delete --overwrite always
  --exclude /workspace/.services --no-lock` (Restore access: store read-only). `always` checks every file's content
  and rewrites only mismatching parts, so a file tampered to the same size with its mtime put back does not survive
  an undo; the cost is one read of the workspace. The restore's bound scales with the workspace's last measured size
  (75 s floor; the per-GB figure from P3), and the card says "Putting files back…" while it runs.
- **Take ahead:** an off-path snapshot when a changing reply ends and the workspace is quiet, **and** as the last
  step of every restore (a restore changes every file's ctime, so the next backup would otherwise re-read
  everything). The next reply's undo point is then a small top-up that fits its 30 s; a big `git clone` costs its
  time after the reply, not before the next.
- **Retention:** the service forgets explicit snapshot ids chosen from its own records (restic's `--keep-within`
  counts from the newest snapshot, so an idle workspace would never age out), then `restic prune` when over the
  target or once a day while idle. Prune leaves up to 5 % unused by default (`--max-unused`), so the byte target
  is a loop: forget the oldest, prune, measure the volume, repeat while over (bounded). Prune, `check` and take-ahead hold the same per-workspace exclusive as every
  helper and are killed by a reply's change or an Undo, so nobody waits on them.
- **Erasure:** deleting a chat's checkpoints is `forget` of those tags **then** `prune`, bounded and retried; it is
  not reported done until the prune has run. Deleting a workspace or room removes the whole volume, store included.
- **Housekeeping:** `--insecure-no-password` (encryption adds nothing; the boundary is the volume, and no fake secret
  sits in the code); `--no-cache` (read-only root); `GOMAXPROCS=1` and a `GOMEMLIMIT` under the helper's memory;
  `unlock --remove-all` at the start of each writing step, sound only because the service runs one helper at a time
  per workspace; `--quiet`, stderr discarded, so no path restic prints is ever logged: exit code and counts only.

**Containment on restore rests on the mounts, not on restic.** In Restore access the helper's root and `/checkpoints`
are read-only, so `/workspace` is the only place anything can be written, whatever a planted symlink points at.
restic's restore works by path, so a writer racing it is not covered: the container is still removed before every
restore, as today. The helper always runs the base runtime image, never a dev workspace's package-set image, so no agent-chosen package can
replace `restic` in a container that holds four capabilities.

**A damaged store.** (a) As today (`PresenceOf`), "not there" and "could not look" stay apart: a restic error never
reads as absence, since the core then records the way back as lost for good. (b) A restore that fails on a bad pack
leaves the workspace half restored and a rerun will not finish it, so the half-restored messages stay. (c) A daily
`restic check` on the idle step; on failure the store is deleted and made afresh, every record answers "That undo
point is no longer kept.", and the admin Sandbox page shows it. An OOM kill (exit 137) is the ordinary loud
"couldn't be saved", never a hang.

**Why not (a) alone:** it fixes the silence and the disk, but a 10 GB project still gets one or two whole copies,
still fails on big trees, and still restores by rewriting everything. **Why not (c):** APPSVR2 and most self-hosters
are on ext4; a public product can't make undo depend on the filesystem. **Why not (b), (e), (f):** above.

## Decided (default; Jeff can override)

1. **Undo puts dependency folders back** (`node_modules`, `.venv`, build output). This is the only answer consistent
   with the egress design ("Remedy: undo the turn that planted them"): a planted package must go when its turn is
   undone. Dev-workspaces §8 and its settled point 5 are updated to match in the same change.
2. **The line when there is no undo.** Scratch workspace: the reply runs, and its card says one of "No undo for this
   reply: the workspace was too big to save in time.", "No undo for this reply: the disk is nearly full.", "No undo
   for this reply: it couldn't be saved." Dev workspace (milestone 4): before the first change runs, an
   approval-style card asks the person whose turn it is: *Carry on without undo* or *Stop*; unanswered, it stops.
   The model is still told, as today.
3. **Undo space.** A target of as much again as the workspace, at least 1 GiB, at most an admin number (default
   10 GiB, on the admin Sandbox page), measured as the store volume's real bytes. It is a target, not a bound: the
   newest point and the newest Redo copy are never dropped by it, so the store can sit at the target plus two points,
   and the first point is a whole compressed copy. Oldest points go first; 7 days and 20 points stay as outer bounds.
4. **The hard floor (milestones 1 and 2):** no undo point is written while the store's filesystem has under 10 %
   free (an admin setting); the reply gets the "disk is nearly full" line. This is what protects Postgres.
5. **Service data.** `/workspace/.services/*` (dev workspaces' databases) is left out of undo points and out of
   restores, because a copy taken while a database runs isn't safe to put back. A restore still stops the
   container; declared servers relaunch after it (dev-workspaces §8). The confirm says "Files go back; the data in
   .services does not."
6. **Newest-only through milestone 2.** "Undo this reply" on every reply is deferred: on an older reply it also
   undoes every later change, including ones from the person's other chats in the same workspace, so that label
   would mislead. If built later it is "Go back to before this reply", with the list of what goes with it.
7. **Backup.** The nightly script keeps skipping checkpoint volumes; undo history is not a backup. A workspace
   restored from a nightly backup has no store: first use makes one, and old records answer "no longer kept".
8. **Migration.** On the upgrade that brings the store, existing `.tar.gz` checkpoints are deleted (APPSVR2's are
   test leftovers of 32 KB at most) and their records answer "That undo point is no longer kept." No dual path; the
   release notes say so for any other self-hoster.
9. **Supply chain.** restic from Debian's trixie package in the runtime image, version recorded in the image's
   report; the helper keeps no network, so restic never reaches anything.
10. **Observability.** Undo bytes per workspace and in total, and a count of failed undo points, on the admin
    Sandbox page.

## Prove first (before milestone 2; throwaway prefix on APPSVR2, never the running stack)

| # | Claim | How | If false |
|---|---|---|---|
| P1 | A sealed helper (0:0 in the user namespace, four caps, read-only root, no network) backs up and restores owners, modes, times, symlinks, hard links; an unreadable file gives exit 3, which the service treats as no undo point and forgets | restic 0.18 on a workspace with 10001 files mode 000, a symlink, a hard link; a file the helper can't read | add the needed flag, or keep tar for that case |
| P2 | Incremental backup of 10 GB / 200,000 files with 5 changed fits well inside 30 s on 1 CPU; first backup, and first backup after an in-place restore, timed; peak memory at 1,000,000 small files under `GOMAXPROCS=1` and `GOMEMLIMIT` stays under the 1 GB limit (rule of thumb ~1 GB per 7M blobs: tight, unmeasured) | time and measure each | take-ahead carries more; lower the file count a workspace may hold for undo, said on the card |
| P3 | `restore <id>:/workspace --target /workspace --delete --overwrite always`: run first with `--dry-run -vv`; then rewrites only differing files; a same-size file with mtime reset is put back; `.services` is left alone; a symlink planted at a directory position, pointing at `/checkpoints` and at `/etc`, lands nothing there; a rerun finishes a cut-short restore; per-GB restore time measured | plant each case, kill a restore midway, rerun | restore into an empty `/workspace` as today (keeps every other gain) |
| P4 | A backup or prune killed at its bound leaves the repository usable; a flipped byte in a pack makes restore and `check` fail, never restore wrong content | SIGKILL each mid-run, then `check`; flip a byte, restore | prune only while idle, `check` after each prune |
| P5 | `restic diff` of two snapshots of an untouched workspace is empty, including backup → restore of the same snapshot → backup (tree ids likely differ there, since ctime is stored) | backup, `cat` files, backup; backup, restore, backup | keep the fingerprint |

## Acceptance scenarios

- **10 GB node project** (`node_modules` 2 GB, `.git` 3 GB), milestone 2: a reply editing 3 files gets an undo point
  that adds well under 50 MB; undoing it rewrites those 3 files within one read of the workspace; `npm run dev`
  relaunches and works without a reinstall; the next reply's undo point fits its 30 s (take-ahead after the restore).
- **50 MB notes folder:** behaves as today, faster; 20 replies deep, undo space stays under the 1 GiB floor.
- **Two replies in a row, undo the first:** through milestone 2 the card offers the newest only; the API's undo of
  the first (as today) names the second as also undone, both read undone after, and Redo brings both back.
- **Restore while a dev server runs:** the server stops, the files go back, the server relaunches with its log, and
  `.services/postgres` is untouched and Postgres starts.
- **A workspace at its target:** the next reply's undo point is made; the oldest go; the newest point and its Redo
  are never the ones dropped. **Disk under 10 % free:** no undo point; the card says the disk is nearly full.
- **No undo possible:** scratch: the reply runs and its card says why; dev: the person chooses before anything runs.

## Milestones (smallest first)

1. **Loud, capped, floored, still tar** (small; this is the slice that answers the worry now).
   `CheckpointState.Failed` carries a reason (too big in time / disk nearly full / couldn't save); `CheckpointView`
   sets `WhyNot` for `UndoPoint.None`, which the card already shows; the snapshot script checks the free-space floor
   first (`df` of `/checkpoints`), then prunes by the store volume's bytes against the target (workspace size from
   `du` in the same helper), sparing the newest point and the newest `undo-` copy.
2. **The restic store with take-ahead**, timed with dev workspaces (nothing on APPSVR2 is large enough to need it
   yet) and gated on P1–P5: undo point, Redo copy, restore, erasure, retention and the damaged-store path through
   restic; take-ahead after each changing reply and each restore; tar scripts go; old checkpoints deleted on upgrade.
3. **Optional, later:** "Go back to before this reply" on older replies, and a "files that changed in the workspace
   during this reply" list from `restic diff`. That list is the first workspace-chosen text to flow service → web:
   the read is bounded (stop after N lines), paths are length-capped with control and bidi characters stripped,
   rendered as text, and shown only to people who may see that workspace's files.
4. **With dev workspaces:** the carry-on-or-stop card, `.services` left out, servers relaunch after restore, the
   helper pinned to the base image.

## Deferred

- Restore one file from an undo point ("get this file back"): the store supports it; a UI later.
- Reflink fast path on XFS/btrfs sandbox filesystems: only if P2's numbers disappoint.
- A per-org total for undo space: only if per-workspace targets and the floor prove not enough.
- Nightly backups as restic snapshots (deduplicated nightlies): a separate backup design.
- Remote boxes keep "no undo; undo there is git" (reach-a §1).

## Questions for Jeff

None open. Review 1's owner decisions are recorded above as defaults (1, 3, 6, 8); any of them can be overridden.

## What can we delete?

- With milestone 2: both tar scripts, the `.partial` handling, the two-step "copy, empty, unpack" restore, and the
  count-based `KeepCheckpoints` as the main rule (it becomes an outer bound). `CreatedWhileBusy` stays only if P2
  shows on-path snapshots still need the wait-then-snapshot-anyway.
- **Not deletable:** the half-restored messages (a bad pack can still leave a half restore that a rerun won't fix).
- **Unproven:** the fingerprint (`Fingerprints.cs`, its 200,000-entry and 10 s limits, the request-clock pause in
  `PodmanSandboxRunner`); it goes only if P5 shows an empty `restic diff` is a reliable "unchanged".
- Dropped from this design in review: the `CACHEDIR.TAG` exclusion, `--overwrite if-changed`, and per-reply undo on
  the required path.
- Not added: overlay layers, a root helper, a shadow git store, per-org quotas, or any new network path.
