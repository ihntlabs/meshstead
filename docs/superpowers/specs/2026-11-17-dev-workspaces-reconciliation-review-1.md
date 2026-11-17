# Review 1: dev workspaces, reconciled with sandbox egress and workspace undo

Reviewed: `2026-11-17-dev-workspaces-reconciliation.md` ("recon") at f4e9db6 on `origin/dev` 760e7c5, against
`2026-11-12-dev-workspaces-design.md` ("dev"), `2026-11-16-sandbox-egress-design.md` ("egress"),
`2026-11-16-workspace-undo-design.md` ("undo") and its review 1, the lifecycle spec, and the code on this worktree
(`src/Meshstead.Sandbox`, `src/Meshstead.Web/Lifecycle`, `deploy/`, README "The sandbox").

## Verdict

**Sound with changes.** The conflict list is the right one, C2, C7, C9 and C10 hold, the DP0 finding is real and its
arithmetic is right, and C5's description of the built lifecycle is accurate. Two things must change before a D1 plan
is written (CR1, CR2), and the egress spec must be amended before an E1 plan is written (I7). Four decisions were
made here that belong to the owner (Questions).

**What I did not verify.** I ran no probe and opened no ssh session: every statement about engine or kernel
behaviour below is either read from recon's recorded output or is reasoning, and is marked as such. I did not check
Podman 4.x or crun. I spot-checked recon's line cites into dev, egress, undo, lifecycle, retention, deploy, README
and the code (all the ones I checked are right); I did not check every one.

## Checked and confirmed

- **Neither E1 nor undo M1 is on `dev`** (recon 8-10). `grep -r "egress.sock\|PYTHONNOUSERSITE\|nearly full\|seccomp"`
  over `src tests web/src deploy` returns nothing. `docs/superpowers/plans/` holds no egress, undo or dev plan.
- **C5, the built lifecycle** (recon 137-141). Archive stops the container and keeps the files:
  `ArchiveRoom.cs:40` sends `StopWorkspace`; `WorkspaceMessages.cs:73-86` calls `StopAsync`, tried once. Delete
  erases at once: `DeleteRoomEndpoint.cs:102-116` marks the room and sends `DeleteRoom`; once the chats are gone
  `DeleteRoomHandler.cs:84` sends `RemoveWorkspace` in the closing commit and again after 720 s (`:93`,
  `DeleteThreadHandler.cs:22`); `WorkspaceMessages.cs:69-70` calls `DeleteWorkspaceAsync`, which removes the
  container and both volumes (`PodmanSandboxRunner.cs:250-262`). There is no grace and no restore after delete. The
  three guards are in the web dialog only (`DeleteDialog.vue:44-47` typed name, `:117` download); the endpoint
  checks authority (owner or any admin, `DeleteRoomEndpoint.cs:43`) and nothing else.
- **DP0 arithmetic** (recon 160-163, 379-382). `0xdb` is bits 0, 1, 3, 4, 6, 7: CHOWN, DAC_OVERRIDE, FOWNER,
  FSETID, SETGID, SETUID. Six, in `CapPrm`, `CapEff` and `CapAmb`, for a 10001 exec in a container created as 10001
  with `--cap-add`. The output supports the conclusion that dev 109-111 as written gives the agent the six. The
  `find -writable` list (recon 385-388) is still valid in that container, because `access(2)` drops capabilities for
  a non-root real uid.
- **The seal today** (recon 10, 92, 156): `SealFlags.cs:39`, `:91`, `:98-100`, `:131-134` are as cited. All three
  exec call sites set `User = SealFlags.User` (`PodmanSandboxRunner.cs:348`, `:442`, `:516`).

## Critical

### CR1. C10 puts an agent-writable directory on the PATH the root install exec would inherit

- **Where.** Recon 238-240: "the dev profile's `PATH` includes `/workspace/.local/bin` and the pinned toolchains'
  shim directories, listed in the seal." Recon 165-168 describes "one exec path that always sets the user". Today an
  exec passes no environment and gets the container's (`PodmanSandboxRunner.cs:339`: "No Env here: an exec gets the
  container's environment").
- **Problem.** The install is a second exec path, as root with six capabilities. Built the way execs are built
  today, it inherits a PATH with a directory 10001 writes. A maintainer script that calls a tool by bare name
  (`ldconfig`, `update-alternatives`, anything not installed) then runs the agent's file as root with
  `DAC_OVERRIDE`, `SETUID` and `CHOWN`. That is dev's anti-goal "agent-writable state that a privileged step later
  trusts" (dev 56) and undoes C6.1. Dev 138-139 says "a fixed argument list and a sealed environment"; recon does not
  carry it and its C10 line points the other way.
- **Replacement, in C6.1.** "There are exactly two exec shapes in a dev container. **Agent exec:** user
  `10001:10001`, the container's environment. **Install exec:** user `0:0`, an explicit environment that replaces the
  container's (`PATH=/usr/sbin:/usr/bin:/sbin:/bin`, `HOME=/root`, `DEBIAN_FRONTEND=noninteractive`, `TMPDIR` a
  root-only directory, the proxy variables), working directory `/`, fixed argv. Nothing under `/workspace`, `/tmp` or
  `/dev/shm` is on its PATH or is its cwd. Test: a file named `ldconfig` planted in `/workspace/.local/bin` and in
  `/tmp` does not run during an install (control: with the container's PATH, it does)."

### CR2. `--userns=nomap` in D1 rests on a case that was not probed and that I expect to fail

- **Where.** Recon 101-104 (C3.3, "every container of a workspace, helpers included, uses that workspace's
  mapping"), 151 (C5.5, ownership renormalised on each dev on/off), 171-173 (C6.2), 257 (D1), 289 (the normalisation
  timing: "Can run now", not run), 484-497 (DP3).
- **What the probe covers.** DP3 touched a file in a fresh volume as nomap root (recon 489-492). It never opened a
  volume written under the default mapping. Dev rooms reuse the room's existing volume (dev 499-500), and every room
  has a checkpoint volume a default-mapping helper created as `0:0` (`HelperFlags.cs:24-27`, `:33`).
- **Problem (reasoning, not run).** Under nomap the intermediate id 0 (the sandbox account) is not mapped: recon
  495 shows the default map has `0 → 1000`, recon 491 shows nomap has only `0 1 65536`. Files owned by the sandbox
  account, which is every file a default-mapping helper root made, including the checkpoint store, appear as the
  overflow id, and the kernel does not apply `CAP_DAC_OVERRIDE`, `CAP_FOWNER` or `CAP_CHOWN` to an inode whose owner
  is unmapped. So a nomap helper could not write the existing checkpoint store or re-own those files, and the
  "normalise in a nomap helper" step of recon 289 cannot fix them. Everything else in the volume shifts by one and
  needs a recursive chown on every toggle, whose cost is the unrun probe.
- **Also unexplained.** Dev expects nomap to cost "a one-time copy of the image per mapping" (dev 244, 439). Recon
  reports "no extra storage" (recon 171-172, 485-487) with no command shown and no statement that the store had
  never held a nomap container before the "before" figure was read. A 0.19 s first create is not what a shifted copy
  of a ~1 GB image looks like, so either the engine maps ids at mount time on this kernel or the copy already
  existed. The document should say which.
- **Replacement.** Take nomap out of D1 and put it back where dev had it (W4, with gVisor). That deletes C3.3,
  C5.5's renormalisation, the per-workspace mapping in the seal delta (recon 236-237) and the DP3 follow-up. If the
  owner wants it in the first tier, make it one mapping for **every** workspace and helper (one primitive, one
  migration), as its own slice gated on: (a) an existing default-mapped workspace volume and checkpoint volume opened
  by a nomap helper with the four helper capabilities, read, write and chown each tried; (b) the migration's time on
  200,000 files; (c) storage before and after on a store that never ran nomap, command shown.

## Important

### I1. C6.1's property is an engine policy seen on one engine; make it a runtime check, and close the evidence gaps

- **Where.** Recon 165-170, 391-408.
- **Problem.** (a) The same `-u 10001:10001` exec holds six capabilities in a 10001 container (recon 381-382) and
  none in a `0:0` container (recon 396-398). The difference is how Podman builds the exec, not a kernel rule, and it
  was seen on Podman 5.7.0 with runc 1.4.0 only. README supports "Podman 4.0 or later" (README:544), egress was
  probed on 4.9.3 (egress 59), and crun is the usual runtime elsewhere. (b) Creating the container as `0:0` makes
  the default fail open: an exec that omits `User` is root with six capabilities, where today it is 10001
  (`SealFlags.cs:49`). (c) The working variant's output omits `NoNewPrivs` and `CapInh` and never runs the setuid
  binary (recon 396-400; the setuid run at 383-384 is in the failing container). With `CapBnd` still `0xdb`,
  no-new-privileges is the only thing between a setuid-root file in the image and the six capabilities. (d) The
  create commands for `probe-dws-caps5` and `-caps6` are not shown (recon 381, 401).
- **Replacement.** Keep the `0:0` design. Add: "When a dev container is created, before any agent command, the
  service runs one agent-shaped exec that reads `/proc/self/status` and refuses the dev profile (container removed,
  reason on Admin → Sandbox and in `/status`) unless `CapPrm`, `CapEff`, `CapInh` and `CapAmb` are zero and
  `NoNewPrivs` is 1. The exec helper takes the user as a required argument; no call site may omit it." Re-run the
  working variant recording `NoNewPrivs`, `CapInh` and a setuid-root binary, and once each on Podman 4.9.3 and under
  crun, or state the dev profile's engine floor.

### I2. D0 turns a host file into a hard dependency of every container, and its workload evidence is thin

- **Where.** Recon 199 ("a missing seccomp file makes Podman refuse"), 211-215, 256 ("Needs: none"), 459-461.
- **Problem.** (a) The service runs in Docker and passes Podman a host path. An install that upgrades without the
  new host step loses every workspace, sealed ones included, until someone places a file by hand; there is no
  installer yet. (b) The seal checks only the path string (recon 215), so a changed profile under the same path is
  never applied to a running container. (c) "Probed: node workers, npm, git, apt and dpkg still run" (recon 213-214):
  the output shows `npm --version`, `git init`, and the version banners of apt and dpkg (recon 454-461). No install
  ran under the profile; DP8's real `apt-get install` had no seccomp option (recon 578-580). (d) `io_uring_setup`
  changes from `ENOSYS` today to `EPERM` (recon 429, 440); `unshare` is refused whole, including flag sets that need
  no privilege. (e) Existing sealed containers are replaced once when the seal changes; with a five-minute idle reap
  that is harmless, but say it.
- **Replacement.** "The profile is a file in the repository, embedded in the sandbox service. At start the service
  writes it to a directory it shares with the host (E1's egress directory parent, or until then the mounted Podman
  directory) as `seccomp-<sha256 prefix>.json`, and passes that host path. The seal checks the exact name, so a new
  profile replaces containers. No host step." Keep `ENOSYS` for the `io_uring_*` calls. Filter `unshare` on
  `CLONE_NEWUSER` as `clone` is filtered, or state why not. Before D0 ships, run under the profile: the existing
  seal suite, `npm install`, `pip install`, a `dotnet build`, and a root `apt-get install` with the six capabilities.
  D0's "Needs" becomes "a host-visible directory the service can write".

### I3. C5 is sound, but the built guards do not cover a dev-sized workspace, and it reverses a settled point

- **Where.** Recon 143-145.
- **Problem.** (a) The download guard stops at 2 GiB (`SandboxContracts.cs:125`); past it the dialog says "The
  workspace is too large to download here" (`DeleteDialog.vue:117`, `DownloadZip.cs:24`) and the delete still goes
  ahead on a typed name. The owner's "It does cover it" (lifecycle 162-163) was said of scratch-sized workspaces.
  (b) `.services` databases are in no undo point (undo 151-154) and in a nightly tar only as a live copy. (c) The
  only way back after a delete is the nightly workspace backup, kept 14 days (`deploy/backup-workspaces.sh:16`, `:52`),
  and it is an optional cron. Recon does not mention it. (d) Dev settled 10 is marked "(live use)" (dev 509-510).
- **Replacement.** Keep the decision (one reversible path, and delete is the privacy act: lifecycle 133-135). Add:
  "For a workspace over the zip limit the dialog says the download cannot hold it and that Archive keeps it; the way
  back after a delete is the nightly backup, when it is installed, for its retention period." Move the reversal to
  the questions (Q2).

### I4. The disk floor arrives last, and the largest disk user is missing from C4

- **Where.** Recon 118-123, 130-131, 262.
- **Problem.** (a) Recon 115-116 says E1 makes disk filling easy "before any dev slice", then ships the command-side
  floor in D6, the last slice. Sandbox storage shares Postgres's filesystem at 76 % (recon 344-345). (b) "Deleting
  still works" (recon 119-120) while "new commands and writes are refused": `rm` is a command. Dev's "except ones
  that free space" (dev 202-203) cannot be decided from a command's text. (c) The nightly backup writes a whole
  gzipped copy of every workspace volume per night for 14 nights into the sandbox user's home
  (`backup-workspaces.sh:15`, `:34`, `:52`). With 10 GB dev workspaces that outgrows undo's target and is not in the
  "one footprint, stated once" line.
- **Replacement.** Ship the command-side floor with undo M1 (the same `df`, one setting) or at the latest in D1.
  Define the refusal: "below the floor, `write_file` and new commands are refused with the reason; the file tools'
  delete, Stop, Reset and the admin Delete still work." Add the backup directory's bytes to Admin → Sandbox and to
  the storage warning.

### I5. C2.3 widens something the owner accepted in exact words

- **Where.** Recon 75-78; egress 85-87 ("Only while a command runs"), 228 ("be driven remotely through a reverse
  shell while a command runs").
- **Problem.** A declared server keeps relays open for the idle period (2 h in the spike's figures) and for as long
  as an open tab polls a preview, up to the maximum age. The acknowledgement a shared room's admin ticks (egress
  24-25) does not say so. Connections a server makes between commands are in flight for no command, so egress's
  attribution and the footer (egress 116-119, 129-132) see nothing unless a rule is stated.
- **Replacement.** State the rule: "a server's connections count for the next command in that workspace, as a
  leftover's do (egress's test `a_download_started_by_an_earlier_commands_leftover_marks_the_command_it_lands_in`)."
  Add the line to egress's "What Jeff accepts". Put the widening to the owner (Q3).

### I6. Missing conflict: a preview carries a sealed room's data out through the viewer's browser

- **Where.** Recon 71-74 (C2.2 keeps the shared-room floor by leaving network off), 259 (D3).
- **Problem.** In a shared room with network off, host-side `web_fetch` still works (egress 26), so the agent can
  still read a hostile page. It can then serve a preview whose page puts the room's messages in an image or fetch
  URL; a member's browser sends them. Dev's header hygiene (dev 326-327) does not restrict what the page loads. This
  is the floor for other people's words, so it is fixed, not a dial.
- **Replacement (a new C11).** "While a room's network is off, every preview response carries a
  `Content-Security-Policy` that allows only the preview's own origin (`default-src 'self'` plus what hot reload
  needs, `form-action 'self'`, no navigation helpers). Test in a real browser: a preview page's request to another
  origin is blocked (control: with the room's network on, it is sent)."

### I7. C1.3 leaves two rules standing, and the dependency runs the other way

- **Where.** Recon 45-50, 269-270.
- **Problem.** (a) "If E1's plan keeps the reseal, dev uses socket presence and the difference is written down"
  keeps two meanings of "network off". E1 has no plan yet, so this document is where it gets decided. (b) Recon says
  D1 is planned "as soon as E1's plan fixes the networked profile and socket". It is the reverse: C1.2, C1.3, C2.3
  and C10's profile record change what E1 builds, so egress must be edited before E1 is planned. (c) Socket absence
  is not the control. The control is the service refusing the workspace's key and the core cutting its relays
  (egress 51-53, 86-87); a leftover socket file must not mean network on, and the seal cannot see it. (d) Under "every
  container that may ever have network mounts its own directory", a sealed shared room gains a host bind mount; that
  changes dev's "sealed profile is unchanged" (dev 59-63) and egress's `nothing_of_the_host_or_the_core_is_mounted`
  (egress 113). (e) The mechanism was probed with a listener run by the login user (recon 510-522). The service
  re-creating the socket from inside Docker is H4, not run.
- **Replacement.** "Decided: one rule. Network off means the service refuses that key's connections and has cut its
  relays; `egress.sock` is also removed so tools fail fast. No container is recreated for a toggle. Profiles: sealed
  (no mount; scheduled checks only), workspace (its own directory mounted read-only, whatever the toggle says)."
  Order: accept this, edit egress 38-44, 86-87 and 111-113, run H4, then plan E1.

### I8. C3.1 does not say whose record, and the sandbox service keeps no state

- **Where.** Recon 96-99, 257 ("package list in service state").
- **Problem.** The sandbox service has no store: no file or database access anywhere in `src/Meshstead.Sandbox`,
  and it holds "not the database" (README:605-606). Checkpoint records are the core's (`WorkspaceCheckpoint`,
  `DeleteRoomHandler.cs:77`). Dev left the location to the builder (dev 521); with C3.1 it becomes a decision the
  plan cannot start without.
- **Replacement.** "The core owns the package set (one document per workspace) and sends it with each run, as it
  sends the checkpoint id. `WorkspaceCheckpoint` gains the set's id; so does the Redo copy's record. The sandbox
  service stays stateless."

### I9. Build order

- **D0 first is right**, with I2's changes. It needs no E1.
- **D5 is too loose.** Until restic, a dev workspace past about 0.9 GB has no undo on any reply (recon 241-244), so
  C3.1's package rollback and egress's remedy "undo the turn that planted them" do nothing in dev rooms, shared ones
  included, and D6's "Reset is an undo point, then a wipe" has no point to make. Replacement: D5 directly after D1,
  before D2; run UP1-UP5 now (recon 292 says they can).
- **D1 builds a replay that D4 deletes** (recon 257, 260, 619). The replay is the spike's slow, drifting path (dev
  85-87) and fails in a room whose network was turned off after an install. DP8 through the socket needs only E1,
  which D1 already needs. Replacement: run DP8 as soon as E1 exists; if it passes, D1 builds the layer in the sealed
  helper per workspace and never ships a replay; D4 shrinks to sharing, collection and the drift report.
- **Missing from D1:** how the dev image reaches the sandbox user's store (today the operator builds the runtime
  image by hand, README:554-569, and there is one `Image` setting, `SandboxSettings.cs:13`); "Turn off dev"; the
  audit and admin notice for "Turn on dev" in a shared room (egress 31-32 audits its switches); where C6.3's limit
  tunables ship.

## Minor

- **C6.5** (recon 178-183) generalises from one host. README:571-575 is already conditional ("if it is missing"),
  and `PodmanSandboxRunner.cs:31` already names `memory pids cpu`. Older systemd does not delegate `cpu` by default.
  Replacement: no README or code edit; C6.5 becomes "the home tier adds no delegation step beyond today's".
- **C9** does not say whose key the build's egress runs under, or that the room's toggle applies. Replacement: "the
  build uses the requesting workspace's key and toggle; a network-off room can still start from a layer another
  workspace built."
- **C1.2, C1.5.** Say who runs the tunnel client (10001; it is the agent's content either way) and that
  `control.sock` gets egress's parser discipline (fixed framing, size and time bounds, egress 46-48): it is parsed
  by the holder of the Podman socket.
- **C4.3** recommends XFS with `prjquota` for every self-hoster before DP1 has run (H1). Mark it provisional on H1.
- **C10 undo card.** Deferring the carry-on-or-stop card to D5 reverses undo decided 2 (undo 142-143) for the
  period before D5; say so in the list of edits (recon 627-631 lists undo 140-144 but not as a reversal).
- **Naming.** The document will be public with the repository. "Jeff can override" appears in every resolution and
  "home tier" names a deployment size by a setting the product is not limited to. Replacement: "the owner";
  "single-host tier" and "multi-team tier" (dev uses the same words and needs the same edit).
- **Evidence.** Show the storage measurement command for DP3 and DP8 (recon 485-487, 590-591).

## What else to delete or simplify

- **nomap from D1** (CR2), with C3.3 and C5.5.
- **D1's replay** (I9).
- **The concurrency queue "that says its place"** (recon 176-177): in the first tier, stop the least-recently-used
  idle workspace or refuse with the reason. A queue is workplace-tier.
- **The package-set cap** (recon 262): the floor and the soft cap already bound it; one fewer number.
- **Service templates** in D2 (recon 258): declared servers plus the prompt line about `.services` are enough for a
  first slice; templates when a second service is asked for.
- **The drift report** (recon 260): workplace tier, with the audit log.
- **H2 and H3**: nothing in D0-D6 uses them.

## Host changes: needed before a plan, or not

| # | Verdict |
|---|---|
| H4 | **Needed before the E1 plan** if C1.3 is adopted: it is the only probe of the service, in Docker, re-creating the socket a Podman container sees. |
| H5 (reads) | Needed before the E1 plan (egress verify 6). The load test waits for E1's build. |
| H1 | Not needed for D0-D5. Needed before C4.3 is written into README or setup, before H6, and before D6 or W2. Cheap; run it early. |
| H6 | A deployment choice, not a probe (Q4). No plan waits on it. |
| H2 | W3 only. Wait. |
| H3 | W4 only. Wait. |

Needed before the D1 plan and not host changes: the install-exec environment (CR1), the decision on nomap (CR2), the
working-variant re-run with `NoNewPrivs` and a setuid binary (I1), real installs under the seccomp profile (I2),
where the package set lives (I8).

## Questions for Jeff

- **Q1 (recon's), widened.** Is the read-only TLS proxy still required for workplace installs, and does the
  single-host tier still "adopt the TLS proxy when it is built" (dev 486-487)? Recon C2.5 drops the second half
  without saying so.
- **Q2.** C5 reverses dev settled 10 (the 7-day deletion grace, "live use"). Accept, given that the download guard
  does not hold past 2 GiB and the only way back is the optional nightly backup? Default: accept, with I3's wording.
- **Q3.** C2.3: a dev room with a running server keeps its way out open between commands, for up to the idle period
  and longer under a polled preview. Egress accepted a reverse shell "while a command runs". Default: accept as the
  dial, with the line added to the accepted list and to the shared-room acknowledgement.
- **Q4.** Dev owner decision 2 says a dedicated sandbox filesystem "now" (dev 483). Recon makes it H6, "when the
  owner wants it", and every dev slice only warns. Is the first dev slice allowed onto a store that shares
  Postgres's filesystem? Default under the stated principles: yes, warn, with I4's floor shipped first.
- **Q5.** nomap: leave it in the later tier (recommended), or make it one mapping for every workspace as its own
  probed slice?
