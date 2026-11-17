# Review: workspace undo that scales (spec 2bd52b0)

Reviewer: Fable, single design review, 2026-11-16. Spec not edited.

**How this was checked.** Code claims read against `origin/dev` 96dd19b (`Checkpoints.cs`, `HelperFlags.cs`,
`SandboxSettings.cs`, `PodmanSandboxRunner.cs`, `CheckpointView.cs`, `WorkspaceUndo.vue`, `backup-workspaces.sh`):
the "Today" section is accurate where I looked (scripts, 10/7/30/15 defaults, 75 s steps, `WhyNot` only set for
`Ready`, newest-only card, workspace delete removes both volumes). Restic claims read against the **0.18.0 docs
source** (`doc/050_restore.rst`, `040_backup.rst`, `060_forget.rst`, `030_…`, CHANGELOG). **No restic binary here,
so nothing below was run.** Items marked *(inferred)* are my reasoning from the docs, not a quoted statement.

## Verdict

The direction is right: restic in the existing helper is the smallest option that keeps all four floors and makes
undo work on a large tree, and tar-with-exclusions (option a) is the wrong long-term answer because any exclusion
breaks undo as the egress design's remedy for planted files. But the spec as written has **three defects that would
destroy or fail to restore files**, and it is somewhat over-built in M3. Fix the five "must change" items, trim M3,
and it is ready to plan. Milestone 1 can be built now, unchanged apart from M5 below.

## Must change before building

**C1 (Critical). Drop the `CACHEDIR.TAG` rule (Decided 5): it makes undo delete real files.**
`--exclude-caches` leaves a tagged folder's contents out of the snapshot; `restore --delete` then deletes whatever
is not in the snapshot. So one small file decides what an undo destroys:
- An agent (or a hostile page steering it) writes `src/CACHEDIR.TAG` in reply N. Reply N+1's undo point no longer
  holds `src/`. Undoing N+1 deletes everything in `src/`, and the Redo copy has the same hole, so Redo cannot bring
  it back.
- No attack needed: `uv` writes `CACHEDIR.TAG` into `.venv` (from memory, not re-checked), as do pytest, mypy and
  ruff caches. Every undo would delete a uv project's `.venv`, contradicting question 1's "undo leaves a project
  that runs" and the 10 GB acceptance scenario.
Change: no exclusion that workspace content can switch on. Snapshot everything except `.services`. Deduplication
already makes an unchanged `target/` free; a churning one just shortens how far back undo reaches, inside the cap.

**C2 (Critical). The restore command as written nests and wipes.** A snapshot of `/workspace` stores paths as
`/workspace/…`; `restore <id> --target /workspace` lands them in `/workspace/workspace/…`, and `--delete` then
removes everything else. The documented form is `restore <id>:/workspace --target /workspace` (docs: "restore
79766175:/work --target /tmp/restore-work"). P3 would catch this, but the spec should state the right command and
P3 should start with `--dry-run -vv`, as the docs warn.

**C3 (Critical for the egress remedy). Use `--overwrite always`, not `if-changed`.** Docs: `if-changed` "speeds up
the file content check by assuming that files with matching size and modification time (mtime) are already up to
date". Anything running in the workspace can set mtime. A file tampered to the same size with its mtime put back
survives an undo, which is exactly the planted-file case the egress design says undo cures. `always` (the default)
"will verify the existing file content and only restore mismatching parts", so it still rewrites only what
differs; the cost is reading the whole workspace once per undo. Consequence: "finishes in seconds" becomes
"rewrites 3 files; time is one read of the workspace", and the 75 s restore bound must scale with size (state the
bound and show progress). Snapshots are not affected: backup change detection also requires ctime to match, which
an unprivileged process cannot set.

**I1 (Important). Take-ahead belongs in milestone 2, and must also run after every restore.** Without it restic
does not fix problem 2: the first snapshot of a big workspace cannot fit 30 s on one CPU, so M2 alone still says
"no undo" (loudly) for exactly the workspaces it was built for. And *(inferred)* restore "updates the metadata of
all files", which changes every file's ctime, so the next backup re-reads the whole tree: the first reply after
any undo would time out. Fix: an off-path snapshot after each changing reply **and** as the last step of every
restore, both in M2. Add to P2: time the first backup after an in-place restore.

**I2 (Important). The ceiling is not a ceiling yet; add a free-space floor.** Three gaps: (1) the newest point and
Redo are exempt, and the first point is a whole compressed copy, so the store can sit at cap + 2 points; (2) the
cap is applied after writing; a killed backup leaves unreferenced packs that only `prune` frees, so measure the
volume's real bytes, not snapshot sizes; (3) "as much again as the workspace" is unbounded while the workspace
itself has only a soft cap, on a disk shared with Postgres at 75 %. Change: say plainly the cap is a target with
that worst case, and add one hard rule to **M1 and M2**: no undo point is written when the store's filesystem has
less than a set amount free (default 10 %); the reply gets the "No undo" line. That is what protects Postgres.

**I3 (Important). Say what a damaged store does.** The spec covers a killed backup/prune (docs: prune keeps the
repository "usable no matter at which point the command is interrupted") but not a corrupt one. Needed, in a few
lines: (a) keep today's distinction between "not there" and "could not look" (`PresenceOf`): a restic error must
never read as absence, because the core then records the way back as lost for good; (b) a restore that fails on
a bad pack leaves the workspace half restored and a rerun will **not** finish it, so the half-restored message
stays for that case (the "what can we delete" entry is wrong about this); (c) a daily `restic check` on the idle
step; on failure the store is deleted and re-made, every record answers "no longer kept", and an admin sees it.
restic verifies each blob on read (MAC, then SHA-256 against the blob id; a mismatch is the error "wrong data
returned"; 0.18.0 source read, not run), so a corrupt store errors and cannot silently give a wrong undo. Still
add it to P4 (flip a byte in a pack, restore, expect an error).

**I4 (Important). Erasure.** Deleting a chat deletes its turns' checkpoints today (`DeleteAsync`, `rm`). With
restic, `forget` alone frees nothing: the spec must say delete-checkpoints = `forget` those tags **then** `prune`,
bounded and retried, and that erasure is not reported done until the prune has run. Deleting a workspace or room
already removes the checkpoint volume (`PodmanSandboxRunner` 260), so the restic store goes with it; say so.

## Security read (what holds, what to write down)

- **Reach.** Nothing changes: the store is in the checkpoint volume, which only the helper mounts; the agent can
  run the `restic` binary in its own container and has no repository to point it at. The constant password is
  fine; prefer `--insecure-no-password` (0.17+) so there is no fake secret in the code for scanners to flag.
- **Restore outside `/workspace`.** Late research (0.18.0 source read, not run): files are opened `O_NOFOLLOW`
  and a planted symlink is removed and replaced; at a directory position restic `Lstat`s, removes the
  non-directory and makes the directory. The operations are path-based, so a writer racing the restore is not
  covered: keep "the container is removed before a restore". Containment does not rest on this anyway: in Restore
  access the root and `/checkpoints` are read-only, so `/workspace` is the only writable place. Write that
  sentence into the spec, and keep P3's planted symlink (at a directory position, pointing at `/checkpoints`
  and `/etc`) as the proof.
- **An incomplete snapshot must count as no undo point (must change, with C1).** `restic backup` exits 3 when it
  could not read some files and still writes a snapshot. Restoring that with `--delete` would delete the files
  it missed. Exit 3 is `Failed` (and the snapshot is forgotten), unlike tar's tolerated exit 1 today.
- **Snapshot side.** Docs: symlinks "are archived as symlinks, restic does not follow them"; hard links are
  preserved; device files and FIFOs are recorded, not read.
- **Helper image (new, for M4).** The helper runs `settings.Image`. In a dev workspace it must stay the base
  runtime image, never the workspace's package-set image, or an agent-chosen package could replace `restic` in a
  container that holds four capabilities.
- **Logging and the diff path.** restic prints file paths in its errors. The floor "nothing a command carries or
  prints is logged" needs `--quiet`/`--json` with stderr discarded: exit code and counts only. `restic diff` is
  the first time workspace-chosen strings flow service → web: bound the output read (stop after N lines, never
  buffer a million paths), cap path length, strip control and bidi characters, render as text.
- **Exhaustion.** The docs give no memory figures; the forum rule of thumb is about 1 GB per 7 million blobs
  (index in RAM, `GOGC=50` by default), so 1M small files should fit in 1 GB, tightly, with nothing authoritative.
  restic holds the index in memory, so millions of files is the risk. `prune` also leaves up to 5 % unused by
  default (`--max-unused`), so the cap needs a forget, prune, measure loop. P2 must measure peak memory at 1,000,000
  small files, set `GOMAXPROCS=1` and a `GOMEMLIMIT` under the container limit, and an OOM kill (exit 137) must
  be the ordinary loud "couldn't be saved", never a hang. A 1 TB sparse file simply times out, as with tar today.
- **Locks.** `unlock --remove-all` per step is sound only because the service serialises helpers per workspace.
  The new idle steps (prune, check, take-ahead) must take the same exclusive and be killable by a reply or an
  Undo; say so, since a 2-minute prune must never make someone wait.

## Owner decisions

1. **Undo puts dependency folders back: Decided yes (default; Jeff can override).** It is the only answer
   consistent with the egress design ("Remedy: undo the turn that planted them"): a planted package in
   `node_modules` must go when the turn is undone. Update dev-workspaces lines 384 and settled point 5 in the same
   change so the two specs do not disagree.
2. **Space ceiling: Decided (default; Jeff can override): as much again as the workspace, at least 1 GiB, at most
   an admin-set number (default 10 GiB), plus the free-space floor in I2.** The relative rule alone is not a bound
   until workspaces have a hard size limit; a fixed number alone is wrong for both a notes folder and a big repo.
3. **"Undo this reply" on every changing reply: not as worded; defer.** On an older reply it undoes every later
   change too, including ones made from the person's other chats (the workspace spans them). The honest label is
   "Go back to before this reply". It solves neither real problem. Keep the newest-only card through M2.
4. **Migration (delete old tar checkpoints, no dual path): Acceptable.** Nothing real exists (32 KB of test
   leftovers) and the records already have a "no longer kept" answer. Note it in the release notes for any other
   self-hoster.

## Is it over-built? Recommended milestone shape

1. **M1 now, as written, plus the free-space floor.** This alone answers Jeff's worry today: loud, and capped.
2. **M2 = restic + take-ahead + after-restore snapshot, timed with dev workspaces**, since no workspace on APPSVR2
   is yet large enough to need it. Gate on probes; the gate is the right shape.
3. **M3 (older-reply undo, files-changed list): optional, later.** If built, the list is "files that changed in
   the workspace during this reply": with two turns running or two chats it is not strictly that reply's.
4. M4 unchanged.

Probe changes: P3 uses `<id>:/workspace`, `--overwrite always`, dry-run first, symlink at a directory position;
P2 adds 1M files, peak memory, first backup after a restore; P4 adds the flipped byte; P5 should also cover
"backup, restore the same snapshot, backup" (I expect the tree ids to differ because ctime is stored; if so the
fingerprint is not deletable by tree equality alone, compare `restic diff` being empty instead).

## Minor

- Do retention by forgetting explicit snapshot ids from the service's own records. restic's `--keep-within` counts
  from the newest snapshot, not from now, so an idle workspace would never age out; there is no size-based policy.
- Take the workspace size from restic's backup summary (`--json`), not a second `du` walk.
- After restoring from the nightly backup a workspace has no store: first use re-initialises, old records answer
  "no longer kept". One sentence in Decided 8.
- Observability: undo bytes per workspace and in total on the admin Sandbox page; a count of failed undo points.
- "Growing exponentially": growth today is linear and capped at 10 copies; the spec's own numbers are right.

## "What can we delete?"

Right: both tar scripts, `.partial` handling, count as the main rule. **Not deletable:** the half-restored
messages (I3b). **Unproven:** the fingerprint (P5 as extended above). **Add to the list:** the `CACHEDIR.TAG` rule
(C1), `if-changed` (C3), and the older-reply UI from the required path (decision 3).
