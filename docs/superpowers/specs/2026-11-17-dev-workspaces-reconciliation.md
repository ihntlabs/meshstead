# Meshstead: dev workspaces, reconciled with sandbox egress and workspace undo

Date: 2026-11-17. Revision 2: review 1 (`2026-11-17-dev-workspaces-reconciliation-review-1.md`, "review") applied.
Docs only: nothing here is built.

**Inputs.** `2026-11-12-dev-workspaces-design.md` ("dev"), `2026-11-16-sandbox-egress-design.md` ("egress"),
`2026-11-16-workspace-undo-design.md` ("undo") and its review 1, and where they touch sandbox, workspaces or disk:
`2026-11-12-deployment-and-distribution-design.md` ("deploy"), `2026-11-12-event-retention-design.md` ("retention"),
`2026-11-12-chat-and-room-lifecycle-design.md` ("lifecycle"). Code read on `origin/dev` 760e7c5. Neither egress E1
nor undo milestone 1 is on `dev` (no `egress.sock`, `PYTHONNOUSERSITE`, `seccomp` or "nearly full" text in `src/`;
the seal still expects four variables, `SealFlags.cs:39`, `:131-134`). Probes were run on the test host (Ubuntu
26.04.1, kernel 7.0, rootless Podman 5.7.0 with runc 1.4.0, 24 cores, 28 GB), in the login user's own rootless Podman
and, for H4, one throwaway container on the host's Docker daemon; never as the sandbox user. Results are in "Probe
results" below.

Every resolution here is **Decided (default; Jeff can override)** under the standing rules: the owner's own risk is
the owner's dial; fixed floors only for other people's privacy and for secrets; usability counts as much as
security; few concepts, small slices, one primitive over special cases; neutral scope words (org, circle, room,
person, team).

**Names.** Dev's "home tier" and "workplace tier" are called the **single-host tier** and the **multi-team tier**
here: the product is not limited to a home or a workplace, and dev needs the same edit. Dev and undo both number
their checks P1, P2, …; from here on dev's are **DP1–DP7** and undo's **UP1–UP5**. This document adds **DP0**
(capabilities) and **DP8** (package-layer commit).

## 1. Conflicts and overlaps

### C1. Transport: one socket directory, and what "network off" means

- **Where.** Dev §6 transport (dev 278-290): `--network none`, a per-workspace socket directory, a forwarder on
  `127.0.0.1:3128` "started by the service under a uid that 10001 cannot signal" (dev 282-283), the same directory
  also carrying the install shim and the preview tunnel (dev 284), a fallback network if DP6 fails (dev 288-290).
  Egress §1 (egress 37-58) builds this transport now: `<egress dir>/<key>/egress.sock`, mounted read-only at
  `/run/meshstead` in a networked container only (egress 38-41, 111-113), the forwarder **run as 10001**, "killing
  or replacing it harms only that workspace" (egress 42-44), and egress states "This is dev workspaces §6's
  transport (P6), built now" (egress 58). When a room's network goes off the container "reseals at its next
  command" (egress 86-87), meaning it is recreated without the mount.
- **Conflict.** (a) The forwarder's identity. (b) Dev needs the directory in every dev container, network on or off,
  because the shim and the preview tunnel use it; egress removes the mount when network is off, and recreating a dev
  container restarts its servers. (c) Dev's fallback network is still in the spec.
- **Decided (default; Jeff can override).**
  1. **Egress's forwarder wins:** a short Python script run as 10001. The requirement that 10001 cannot signal it is
     dropped. The socket is mode 0666 and mounted in the container, so 10001 can talk to it directly whatever the
     forwarder is; the boundary is the far end (the core decides and dials, egress 51-53). A replaced forwarder can
     only misroute that workspace's own traffic.
  2. **One directory, two sockets, one mount.** `/run/meshstead/egress.sock` (egress's parser, unchanged) and
     `/run/meshstead/control.sock` (the service's own operations: install, server state, the preview tunnel).
     `control.sock` is parsed by the holder of the Podman socket, so it gets egress's parser discipline: fixed
     framing, size and time bounds (egress 46-48), nothing else of the agent's bytes parsed.
  3. **One rule for "network off": the service refuses that workspace key's connections and the core has cut its
     relays.** `egress.sock` is also removed so tools fail fast (H4: `FileNotFoundError` at once), but the file's
     presence is never the control: a leftover socket file does not mean network on, and the seal cannot see it. No
     container is recreated for a toggle. Profiles: **sealed** (no mount; scheduled checks only, egress 125-126) and
     **workspace** (its own directory mounted read-only, whatever the toggle says). This replaces egress's reseal
     for every workspace, not only dev ones, so a sealed shared room now carries a host bind mount: dev's "the
     sealed scratch profile is unchanged" (dev 59-63) and egress's `nothing_of_the_host_or_the_core_is_mounted`
     (egress 113) change with it.
  4. **Order.** Accept this; edit egress 38-44, 86-87 and 111-113 to match (listed at the end); H4 (run, passes);
     then plan E1. Egress must be edited **before** E1 is planned, because C1.2, C1.3, C2.3 and C10's profile
     record change what E1 builds.
  5. **The fallback network is deleted** from dev §6 and from the DP6 row: the transport is proved on a laptop
     (egress 58-60), in the login user's Podman on the test host (DP6) and with the socket made from Docker as the
     sandbox uid (H4).
  6. The **preview tunnel connects out** from the container to `control.sock` (a persistent multiplexed
     connection), because the mount is read-only and the container cannot listen in it. The tunnel client runs as
     10001: what it carries is the agent's content either way.

### C2. Egress default and the per-room toggle

- **Where.** Dev single-host tier: "Today's gate: an allowlist of package hosts, public addresses only, ports 80 and
  443, with the TLS server name checked" and a per-room toggle to turn network off (dev 256-259; owner decision 3,
  dev 485-487; settled 2, dev 498; build step 7, dev 462). Egress: public internet on, any TCP port but 25, no
  allowlist, no card (egress 22, 33, 66); a room with more than one person starts sealed and an admin turns it on with
  a fixed acknowledgement (egress 23-26); one org switch (egress 27); egress replaces dev step 7 (egress 127-128, 236).
  Egress cuts relays when the last in-flight command ends (egress 86-87) and accepts a reverse shell "while a command
  runs" (egress 228); dev's declared servers run between commands (dev 358-361). Egress's prompt head says "You can't
  install system packages" (egress 133-139).
- **Decided (default; Jeff can override).**
  1. **Egress is the single-host tier's network.** Delete dev step 7, the package-host allowlist, the port 80/443
     rule and the server-name check (with the internet open there is nothing for a mismatched name to bypass). Dev's
     per-room toggle *is* egress's room toggle; no second switch.
  2. **Turning a room to dev does not bypass the shared-room floor.** In a one-person room network is on as egress
     says. In a room with more than one person, the "Turn on dev" dialog shows egress's fixed acknowledgement
     (egress 24-25) as a checkbox in the same dialog; unticked, the room becomes dev with network off and installs
     say why (dev 258-259). This is the floor for other people's words, so it stays fixed.
  3. **A running declared server counts as in flight** for egress's relay rule. **What it widens:** egress accepted a
     way out "while a command runs"; with a server running, the way out stays open between commands for up to the
     dev idle period (no command and no preview request, dev 371-373) and, while an open tab polls a preview, up to
     the maximum age (dev 374). A reverse shell started from a server lasts that long. **Attribution:** a server's
     connections between commands count for the next command in that workspace, as a leftover download does
     (egress's `a_download_started_by_an_earlier_commands_leftover_marks_the_command_it_lands_in`), so the footer
     and `ReadOutside` see them. The line goes into egress's "What Jeff accepts" and into the shared-room
     acknowledgement. This is the owner's dial; put to the owner as **Q3**.
  4. **The prompt.** In a dev workspace the dev block replaces egress's sentence "You can't install system
     packages: work with what is there…" with the install instruction and "anything outside `/workspace` is
     rebuilt" (dev 369-370). One cache miss, folded with egress's head change.
  5. The **read-only TLS proxy and write egress stay in the multi-team tier** (dev 261-276; egress 128 agrees) and
     are out of every single-host slice below. Dev also says single-host installs "adopt the TLS proxy when it is
     built" (dev 486-487); this document does not decide that. See **Q1**.

### C3. What a checkpoint carries, and who keeps the package set

- **Where.** Dev: "The package set id is recorded with each checkpoint and restored with it" (dev 172). Dev §8 and
  settled 5 were already revised to undo's answer: dependency folders kept and restored, `.services` not checkpoint
  state, servers relaunch after a restore (dev 384-387, 501-503; undo review 1 owner decision 1). Undo: a restic
  snapshot of `/workspace` excluding `.services` (undo 90-95, 151-154); restore removes the container first (undo
  118-121); the helper always runs the base runtime image (undo 121-122). Dev leaves where package-set state lives to
  the builder (dev 521). The sandbox service keeps no state of its own (no file or database access in
  `src/Meshstead.Sandbox`; "not the database", README 605-606); checkpoint records are the core's
  (`WorkspaceCheckpoint`). `SealFlags.cs:91` compares the image with the one configured image.
- **Conflict.** A package installed with apt lives outside `/workspace`, so the snapshot does not hold it, and
  egress's remedy for planted things ("undo the turn that planted them", egress 226-227) would not remove it.
- **Decided (default; Jeff can override).**
  1. **The core owns the package set**: one document per workspace, sent with each run as the checkpoint id is.
     `WorkspaceCheckpoint` gains the set's id, and so does the Redo copy's record. Restoring sets the workspace's
     package set back; because restore already removes the container, the next start uses the restored set. Undo
     then removes an apt package its turn added, which is what the egress remedy needs. The sandbox service stays
     stateless.
  2. **The seal's image is per profile** (dev image for dev containers); helpers keep the base runtime image.

### C4. Disk, quota and retention

- **Where.** Dev single-host tier: a dedicated filesystem for the sandbox's Podman storage "now", a soft
  per-workspace cap measured after commands, a package-set cap (dev 197-206; owner decision 2, dev 483-484); XFS
  project quotas with a root helper later (dev 208-213). Undo: the test host's storage is on the root ext4
  filesystem at 75 % (undo 44-47; 76 % today, probe); an undo target and a 10 % free-space floor (undo 145-150).
  Egress defers disk quota (egress 153), yet E1 makes `pip install`, `npm install` and large downloads possible in
  every scratch workspace. Retention: "Checkpoints have no retention of their own" (retention 338). README: "a
  workspace has no disk quota" (README 633-634). The usage route already measures a workspace with a bounded walk
  (`SandboxApi.cs:58`, `UsageArgv.cs`). The nightly workspace backup, when installed, writes a whole gzipped copy of
  every workspace volume each night into the sandbox user's home and keeps 14 nights (`deploy/backup-workspaces.sh`
  15-16, 34, 52).
- **Conflict.** Two free-space rules about to be written (undo's floor and dev's cap); disk filling becomes easy
  with E1, before any dev slice, on the filesystem Postgres uses; the backup is the largest disk user and no spec
  counts it; two separate host steps for the same filesystem.
- **Decided (default; Jeff can override).**
  1. **One free-space floor**, an admin setting (default 10 % of the sandbox storage filesystem), used by undo
     (undo 149-150) and by commands, measured by the same `df`. **It ships with undo M1, or at the latest in D1**,
     not with the disk slice. Below the floor, `write_file` and new commands are refused with the reason; the file
     tools' delete, Stop, Reset and the admin Delete still work. Nothing tries to tell from a command's text whether
     it frees space (`rm` is a command too).
  2. **The soft cap applies to every workspace, not only dev**, since E1 makes scratch workspaces large too. It is
     fairness, not a boundary: one command can write past it before it is measured, and only the filesystem bounds
     that. It ships in D6.
  3. **Provisional on H1:** the dedicated filesystem should be XFS mounted with `prjquota` from the start, by
     default a loop-mounted file so no repartition is needed: one root step instead of two, since the same mount
     later carries project quotas (DP1, W2) and undo's deferred reflink path (undo 212). This is not written into the
     README or setup until H1 has run. Setup and the health checks warn when storage shares Postgres's filesystem;
     they never block (Q4). Probe: rootless Podman refuses both size options on ext4.
     **H1 has run (2026-11-18; `2026-11-18-dev-workspaces-probe-results-h1-h3.md`):** XFS with `prjquota` holds as the
     filesystem choice, but rootless Podman refuses both size options on XFS too ("Filesystem does not support Project
     Quota"), so a quota can only come from a root helper that assigns a project id to a volume directory (W2), never
     from Podman's own options. A helper-set limit was observed by the container (`df` shows it; `dd` stops at it; an
     inode limit stops file creation). The writable layer can be capped the same way only if the project is set on the
     whole `overlay/<id>/` directory between `create` and the first start. The README/setup text can now say XFS with
     `prjquota`; the quota helper stays in W2.
  4. **Retention item 6 is answered by undo** (count, age and bytes). Nothing else to build.
  5. **One footprint, stated once** on the admin Sandbox page per workspace, and in the storage warning: files (soft
     cap) + undo store (target) + its package layer (shared) + its nightly backup copies (when the backup runs).
  6. **No package-set cap**: the floor and the soft cap already bound it; one fewer number.

### C5. Lifecycle and teardown

- **Where.** Dev §9: Stop, Reset (typed room name), Turn off dev; deleting a room schedules the workspace's
  deletion after a 7-day grace; unused workspaces flagged after N days (dev 405-416; settled 10, "live use", dev
  509-510). Lifecycle (built): archiving keeps the workspace, stopped, and Restore brings it back (lifecycle 136-137);
  deleting a room erases its workspace at once, after a confirm with counts, a download-everything zip and the typed
  room name (lifecycle 148-149, 160-170). The download holds at most 2 GiB (`SandboxContracts.cs:125`); past that
  the dialog says the workspace is too large to download and the delete still goes ahead on a typed name.
  Retention: a chat delete leaves the workspace unless the private-room option is ticked (retention 254-255).
  Today's idle reap is five minutes (README 616-617; `IdleReaper.cs`). The stop and delete routes exist
  (`SandboxApi.cs:60`, `:62`).
- **Conflict.** Two answers to "a room was deleted by mistake": dev's grace and lifecycle's archive; and the built
  guards were agreed for scratch-sized workspaces.
- **Decided (default; Jeff can override).**
  1. **Archive is the reversible path; delete stays immediate**, as built (delete is the privacy act, lifecycle
     133-135). The 7-day grace is deleted. For a workspace over the zip limit the delete dialog says the download
     cannot hold it and that Archive keeps it. **After a delete the only way back is the nightly workspace backup,
     when it is installed (it is an optional cron), for its retention period (14 nights by default)**; `.services`
     databases are in it only as a live copy. This reverses dev settled point 10; put to the owner as **Q2**.
  2. **No "flagged" state.** The admin list sorts by last use and shows "unused for 30 days" as text.
  3. **Reset is an undo point, then a wipe**, so the newest-only undo card brings it back while undo keeps that
     point. If no undo point can be made, Reset says so (undo's lines) and asks before wiping.
  4. **Idle stays per profile:** scratch keeps five minutes; a dev workspace's idle is "no command and no preview
     request" for the dev idle period, with the wake page (dev 371-374).

### C6. Caps: capabilities and limits

- **Where.** Dev §1: the container gets six capabilities in its bounding set so a root exec can install, and "a
  process running as 10001 holds none of them" (dev 109-111), to be confirmed first (dev 445-447); the install runs
  "with a fixed argument list and a sealed environment" (dev 138-139). Today an exec passes no environment and gets
  the container's (`PodmanSandboxRunner.cs:339`); all three exec call sites set `User = SealFlags.User`. The seal
  refuses any added capability (`SealFlags.cs:98-100`). Limits are left to the builder (spike: 4 GB, 2 CPUs, 1024
  pids, 2 h idle; dev 517-518); undo's timings assume the helper's one CPU (undo 28, UP2); egress caps a workspace at
  64 connections (egress 85); dev caps concurrency per org and per person, with a queue (dev 376-379).
- **Conflict (a defect found by DP0).** On the test host, a container created with `--user 10001:10001` and
  `--cap-add` of the six gives a 10001 exec **all six in its effective, permitted and ambient sets** (`CapEff:
  00000000000000db`, also with an explicit `-u 10001:10001`, through the Docker-compatible API, and through a
  setuid-root binary). Dev §1's claim is false as written; an agent would hold `DAC_OVERRIDE`, `SETUID` and `CHOWN`.
  And the install, built the way execs are built today, would inherit the container's `PATH`, which C10 extends with
  a directory 10001 writes: a maintainer script calling `ldconfig` or `update-alternatives` by bare name would run
  the agent's file as root with the six (dev's anti-goal, dev 56).
- **Decided (default; Jeff can override).**
  1. **The dev container is created with user `0:0`, and there are exactly two exec shapes in it.**
     - **Agent exec:** user `10001:10001`, the container's environment. Probed: `CapInh`, `CapPrm`, `CapEff` and
       `CapAmb` zero, `NoNewPrivs` 1, and a setuid-root binary run by 10001 gains nothing (CLI; compat API shows
       the same zero sets). The container's main process runs as root and 10001 cannot signal it.
     - **Install exec:** user `0:0`, an explicit environment that replaces the container's
       (`PATH=/usr/sbin:/usr/bin:/sbin:/bin`, `HOME=/root`, `DEBIAN_FRONTEND=noninteractive`, `TMPDIR` a root-only
       directory, the proxy variables), working directory `/`, fixed argv. Nothing under `/workspace`, `/tmp` or
       `/dev/shm` is on its `PATH` or is its working directory.
     - **The exec helper takes the user as a required argument**; no call site may omit it. Probed: an exec in a
       `0:0` container that names no user is root with the six (`CapEff: 00000000000000db`), so the default fails
       open and only a required argument closes it.
     - **A runtime self-check.** When a dev container is created, before any agent command, the service runs one
       agent-shaped exec that reads `/proc/self/status` and refuses the dev profile (container removed, the reason
       on Admin → Sandbox and in `/status`) unless `CapPrm`, `CapEff`, `CapInh` and `CapAmb` are zero and
       `NoNewPrivs` is 1. The property is how Podman builds an exec, not a kernel rule, and it was seen **only on
       Podman 5.7.0 with runc 1.4.0**. README supports "Podman 4.0 or later" (README 544), egress was probed on 4.9.3
       (egress 59), and crun is the usual runtime elsewhere; none of those were probed. The self-check makes the dev
       profile safe on any engine by refusing where the property does not hold; the README states the engines it has
       been seen to pass on.
     - **The dev seal** checks user `0:0`, the effective capability set (default set minus `CapDrop`, as Podman
       reports it: `CapAdd=[]`, `CapDrop=[KILL NET_BIND_SERVICE SETFCAP SETPCAP SYS_CHROOT]`) and
       no-new-privileges.
     - **Tests.** A file named `ldconfig` planted in `/workspace/.local/bin` and in `/tmp` does not run during an
       install (control: with the container's `PATH`, it does). An agent command shows zero capabilities (control:
       the install exec shows six). The self-check refuses a container created as 10001 with `--cap-add` (control:
       the `0:0` container passes).
  2. **`--userns=nomap` stays where dev had it**, in the multi-team tier with the gVisor option (W4). DP3 only
     touched a fresh volume; dev rooms reuse an existing volume and every room has a checkpoint volume a
     default-mapping helper created as `0:0` (`HelperFlags.cs:24-27`, `:33`). Under nomap the sandbox account is not
     mapped, so (reasoning, not run) a nomap helper could neither write that checkpoint store nor re-own those files.
     Before nomap is planned anywhere: (a) an existing default-mapped workspace volume and checkpoint volume opened
     by a nomap helper with the four helper capabilities, read, write and chown each tried; (b) the migration's time
     on 200,000 files; (c) storage before and after on a store that never ran nomap, measured with `podman system
     df`. If it is ever adopted, it is one mapping for every workspace and helper (one primitive, one migration).
  3. **Limits are admin tunables** on the admin Sandbox page, shipped in D1, with the spike's figures as defaults; the
     helper keeps taking the workspace's limits (`HelperFlags.cs`), so a dev helper gets 2 CPUs.
  4. **Concurrency: one org cap in the single-host tier.** At the cap the least-recently-used idle workspace is
     stopped; if none is idle, the request is refused with the reason. No queue; the queue and the per-person rule
     (dev 376-379) move to the multi-team tier.
  5. **cgroup delegation: the single-host tier adds no delegation step beyond today's.** README step 5 is already
     conditional ("if it is missing", README 571-575) and `PodmanSandboxRunner.cs:31` already names `memory pids
     cpu`; deploy's installer step (deploy 128-130) stays as written. The test host delegates `cpu memory pids` by
     systemd's default with no drop-in, and a named slice's memory and CPU limits are set without root (DP7). Only
     **io** needs a host change, for the multi-team slice (W3). No README or code edit.

### C7. Who owns the host-prerequisite checks

- **Where.** Dev: "setup checks for it and says so" (dev 201); "what setup and the health check report about each
  host prerequisite" left to the builder (dev 523-524). Deploy: `install` host checks and root work (deploy
  123-130), `doctor`'s Sandbox group (deploy 150-151), Admin → System shows the same checks (deploy 154-155), the
  no-sandbox state (deploy 236-238). Egress: `MESHSTEAD_HOST_ADDRESSES` written by setup (egress 98, 148). Undo: the
  floor. Today: the service reports delegated cgroup controllers (`IEngineInfo.cs:15`, `:49`) and Admin → Sandbox
  shows a warning (README 575).
- **Decided (default; Jeff can override).** **The sandbox service measures what it can see and reports it in
  `/status`**: engine and runtime versions, delegated controllers, the storage filesystem's type, mount options
  (`prjquota`), free space and whether it is Postgres's filesystem, the backup directory's bytes, the seccomp profile
  it wrote (C8.1), the socket directory's modes, the dev profile's self-check (C6.1), an available stronger runtime.
  Admin → Sandbox renders each as found / why it matters / the exact fix. The CLI's `doctor` reads the same status
  rather than re-implementing it, and adds only what the service cannot see (linger, sub-uid ranges,
  `MESHSTEAD_HOST_ADDRESSES`). The installer, or the README until it exists, does the root work. Checks warn; nothing
  blocks except the dev self-check and what fails on its own.

### C8. Kernel surface: what the probes settle

- **Where.** Dev §5 (dev 228-236), DP2-DP5 (dev 438-441), build step 11 (dev 470).
- **Found.** DP2: Podman's default profile on the test host lets 10001 in **today's sealed container** create a user
  namespace (`unshare` and `clone(CLONE_NEWUSER)` allowed) and call `keyctl`; `io_uring_setup` is already refused
  (`ENOSYS`, not listed); `bpf`, `userfaultfd`, `perf_event_open`, `mount` and `fsopen` are refused. DP4: rootless
  Podman applies no AppArmor profile (`apparmor=false`; a named profile is refused with "Apparmor is not enabled on
  this system"; processes show the host's `runc (unconfined)` label). DP5: no stronger runtime is installed; Ubuntu
  26.04 packages `runsc` (0.0~20240729) and not libkrun.
- **Decided (default; Jeff can override).**
  1. **One pinned seccomp profile for every workspace and helper container**, sealed included. It tightens the
     sealed profile, which dev's anti-goal permits (it forbids weakening, dev 54).
     - **Contents (revision 2, probed).** From Podman's default: `clone` and `unshare` allowed only without
       `CLONE_NEWUSER` (an `unshare(CLONE_FS)` still works); `clone3` answers `ENOSYS`, or glibc stops falling back
       to `clone` and threads fail; the `io_uring_*` calls keep `ENOSYS` as today (revision 1's draft had changed
       them to `EPERM`; callers such as libuv fall back on `ENOSYS`); `setns`, `bpf`, `userfaultfd`, `keyctl`,
       `add_key`, `request_key`, `perf_event_open` and the mount family answer `EPERM`.
       **Revision 3 (D0 plan, `2026-11-17-d0-seccomp-profile.md`, probed):** C8.1 was silent on which errno a new
       user namespace gets, and revision 2 answered `ENOSYS` (the default action, probe below); revision 3 chooses
       `EPERM`, with a second rule. It also refuses `open_by_handle_at` (Podman's default allows it to a container
       holding `CAP_DAC_READ_SEARCH`, which every checkpoint helper holds), and keeps only amd64 and arm64 (on
       s390x `clone`'s flags are argument 1, so the argument-0 filter would be wrong there).
     - **Delivery, no host step.** The profile is a file in the repository, embedded in the sandbox service. At
       start the service writes it to the folder that holds Podman's socket (already mounted read-write at
       `/run/podman`; it stays there, nothing moves at E1) as `seccomp-<sha256 prefix>.json`, and passes that
       folder's host path (the compat API refuses inline JSON: "file name too long"). The seal compares the whole
       `seccomp=<host path>` entry in `SecurityOpt`, which Podman reports as passed, so a changed profile has a new
       name and replaces containers. On an upgrade the service's start already removes every container of its
       prefix (`IdleReaper.cs`, `WorkspaceContainers.ReapOrphansAsync`); the seal check is the backstop for one
       that removal could not reach.
     - **Workload evidence.** Under revision 2: `npm install express@4.21.2` ("added 69 packages"), `pip install
       requests==2.32.3` in a venv, and a root `apt-get install jq` with the six capabilities all succeed; node
       workers, fork, threads and subprocesses work. The `jq` install installed nothing: `jq` is already in the
       runtime image (`sandbox-runtime.Dockerfile:17`). The D0 plan re-ran it with `tree`, `sqlite3` and `file`,
       which are not. **Both remaining runs have now been made** (D0 plan, Evidence): the existing seal suite with
       the profile wired into both builders, and `dotnet new`, a NuGet restore, a build and a run in the SDK image.
  2. **AppArmor is dropped** from step 11 and from dev §5: rootless cannot use it. Seccomp plus the runtime option
     carry that layer.
  3. **The runtime option is gVisor only**, from the distribution's `runsc`, when DP5 passes; krun is dropped until a
     supported distribution packages it.
     **DP5 has run (2026-11-18) and it did not pass: the option is dropped for now.** On this host (Podman 5.7.0 rootless,
     `runsc` 0.0~20240729) a container starts only with `--runtime-flag ignore-cgroups --runtime-flag network=none` on
     the default platform, which means memory and CPU limits are not enforced (a 600 MB allocation succeeded under
     `--memory 256m`), and ordinary multi-process work crashes the runtime (20 `spawnSync` calls from node: 0 of 10
     runs succeeded; runc: 10 of 10). Start time was not the obstacle. W4 keeps only `--userns=nomap`; a stronger
     runtime comes back only if a newer `runsc` is probed and passes the same workloads.

### C9. How package layers are built

- **Where.** Dev §3: a background `FROM <dev image by digest>` build with `RUN apt-get install`, "through the egress
  proxy" (dev 165-167). Egress: any Podman network reaches the host and the LAN, which is why the container keeps no
  network at all (egress 55-58).
- **Conflict.** A `podman build` step gets a network by default, which would bypass the core's guard.
- **Decided (default; Jeff can override).** **A layer is built in a sealed helper**: the dev image by digest, no
  network, its own socket directory and forwarder, the install exec (C6.1) of `apt-get install` with the sorted set,
  then `podman commit` of that helper (never a container an agent has run in). The build's egress runs under the
  requesting workspace's key and obeys its room's toggle; a network-off room can still start from a layer another
  workspace built. Probed with an ordinary network for the timing only: a live install of `ffmpeg` in a fresh
  container took 38 s, the commit 2 s, and a no-network start from the committed image ran `ffmpeg` in 3.5 s. DP8
  repeats it through the socket as soon as E1 exists; if it passes, D1 builds a layer per workspace and never ships a
  replay (section 2).

### C10. Smaller overlaps

- **Seal profiles.** Egress makes `Difference` take the expected profile (egress 111-113). Decided: one seal function
  over a profile record; the dev profile is the workspace profile (C1.3) plus listed deltas (user `0:0`, the six
  capabilities, writable root, noexec `/tmp` and `/dev/shm`, the dev image, dev limits, the control socket).
- **Startup files.** Egress runs `bash --noprofile --norc` (egress 205-207), so tools that rely on `.bashrc`
  activation (mise, nvm, a venv) are not on PATH. Decided: the **agent exec's** `PATH` (the container's) includes
  `/workspace/.local/bin` and the pinned toolchains' shim directories, listed in the seal. The install exec never
  inherits it (C6.1).
- **Undo's dev card.** Undo asks the person "carry on without undo, or stop" in a dev workspace before the first
  change when no undo point can be made (undo 140-144, decided 2). Decided: it ships with restic (D2), not before;
  with tar, a dev workspace past 0.9 GB would raise it on every reply. **This reverses undo decided 2 for the period
  between D1 and D2**, which section 2 keeps short by putting D2 directly after D1. Until then a dev workspace gets
  the scratch behaviour: the reply runs and the card says why there is no undo.
- **Room panel and admin page** already exist in part (`SandboxPage.vue` is a status page; usage, stop and delete
  routes exist). The dev slices extend them; nothing new is a separate page.

### C11. A preview can carry a sealed room's data out through a member's browser

- **Where.** C2.2 keeps the shared-room floor by leaving network off; host-side `web_fetch` still works in such a
  room (egress 26); dev's header hygiene (dev 326-327) does not restrict what a preview page loads.
- **Conflict.** With network off the agent can still read a hostile page through `web_fetch`, then serve a preview
  whose page puts the room's messages in an image or fetch URL; a member's browser sends them. This is the floor for
  other people's words, so it is fixed, not a dial.
- **Decided (default; Jeff can override).** While a room's network is off, every preview response carries a
  `Content-Security-Policy` that allows only the preview's own origin (`default-src 'self'` plus what hot reload
  needs, `form-action 'self'`, no navigation helpers). Test in a real browser: a preview page's request to another
  origin is blocked (control: with the room's network on, it is sent). Ships with previews (D4).

## 2. Revised build order

**Before E1 is planned:** accept C1.3 and edit egress (listed at the end); H4 and the reads of H5 (both run, below).

**Prerequisites from other tracks.** **E1** (egress §5, egress 145-149): socket, forwarder, the core's relay, the
workspace profile and seal, toggles, the startup-file rule. **Undo M1** (undo 194-198): loud, capped, floored tar,
**with the command-side floor (C4.1)**. No dev slice needs **E2** (the LAN list) or undo M3. UP1-UP5 can run now.

| Slice | What an agent (or person) can do that it cannot today | Contents | Needs |
|---|---|---|---|
| **D0** | Nothing new: today's sealed and E1's workspace containers can no longer make user namespaces or call `keyctl` | The pinned profile (C8.1), embedded and written by the service; seal checks its hashed name | nothing new: the Podman socket's folder is already shared read-write; the two runs are done (D0 plan) |
| **D1 Dev room, installs by name** | `apt-get install -y ffmpeg` works and the package is there next time; the agent is never root | Admin "Turn on dev" (with C2.2's acknowledgement), its audit event and notice to the other admins (as egress 31-32 does for its switches), and "Turn off dev"; how the dev image reaches the sandbox user's store (today the operator builds the runtime image by hand, README 554-569, and there is one `Image` setting, `SandboxSettings.cs:13`); dev profile (C10) with the two exec shapes, the required user argument and the self-check (C6.1); an image with no 10001-writable directory outside `/workspace`, `/tmp`, `/dev/shm` (probe found `/var/tmp`, `/run/lock`); pinned toolchains; `control.sock`; install tool and `apt`/`apt-get`/`sudo` shims; names validated; package set owned by the core and sent with each run (C3.1); **a layer per workspace built in the sealed helper if DP8 passes, otherwise a replay from the core's set, said in the first command's result**; helpers on the base image (C3.2); the command-side floor if undo M1 has not shipped it (C4.1); limit tunables (C6.3); storage warning on Admin → Sandbox (C7); prompt dev block (C2.4) | E1, undo M1, D0, DP8 |
| **D2 Undo at dev scale** | Undo works on a 10 GB project, so a planted package or file goes with its turn; the person chooses when undo cannot be made | Undo M2 (restic, take-ahead) and the carry-on-or-stop card (C10) | UP1-UP5; D1 |
| **D3 Servers that stay up** | Start a named server, or a database with its data under `/workspace/.services`, that survives between turns, container replacement, a sandbox restart and an undo; read its log | Declared servers, `.services` left out of undo, relaunch after restore (undo M4), idle-means-unused and maximum age, servers count as in flight with their attribution (C2.3), org concurrency cap without a queue (C6.4), room panel Stop and server list | D1 (D2 for the undo half) |
| **D4 Previews** | People in the room open what the agent built, with hot reload | One host per preview (`*.localhost` and wildcard modes), ticket, `__Host-` cookie, interstitial, header hygiene, the network-off CSP (C11), declared ports only, one port range, the `preview` card, the wake page, a persistent tunnel over `control.sock` (C1.6); a registrable domain other than the public address's (connections §13) | D3 |
| **D5 Shared layers** | Two workspaces with the same packages share one layer; unused layers go | Sharing by base digest and set, collection after a grace; deletes D1's replay if D1 shipped one | D1 |
| **D6 Disk and the admin list** | An admin sees each workspace's size, undo bytes, backup bytes, last use and servers, with Stop, Reset and Delete; one workspace cannot quietly take the disk | Soft cap for every workspace (C4.2), the footprint line (C4.5), Reset as undo point plus wipe (C5.3), sort by last use (C5.2), the zip-limit wording (C5.1) | undo M1, D1; H1 before any XFS advice |

**Multi-team tier, renumbered:** W1 read-only TLS proxy and write egress (their own design; Q1); W2 XFS project
quotas with the root helper (DP1), on the filesystem C4.3 recommends; W3 the workspace slice and admission on the sum
of limits (DP7; only io needs a host change), the concurrency queue and the per-person cap; W4 `--userns=nomap`
(C6.2; the gVisor option is dropped after DP5, see C8.3); W5 the audit log of installs, egress verdicts, preview access and server starts,
the package drift report, and a wildcard domain required for non-local installs. AppArmor is gone (C8.2).

**The first slice worth building is D1**, planned once egress is edited and E1's plan fixes the workspace profile and
socket it reuses. **D0 is the first to ship**: a small profile and seal change with no dependency on E1, and it
closes a gap in today's sealed containers; it can go now (its two remaining runs are done, see the D0 plan) or inside E1. **D2 follows D1
directly**: until restic, a dev workspace past about 0.9 GB has no undo on any reply, so C3.1's package rollback and
egress's remedy do nothing in dev rooms. D3 then D4 deliver the design's first goal (dev 35); D4 may not ship before
D3's declared ports exist (dev 331-332). **Run DP8 as soon as E1 exists**: if it passes, D1 ships layers and no
replay, and D5 shrinks to sharing and collection.

## 3. Probe plan

**Safe, read-only or container-only.** Results below.

| Probe | Status | Result in one line |
|---|---|---|
| DP0 capabilities (dev 445-447) | **Run**, working variant re-run in full | Fails as designed (10001 holds the six); with container user `0:0` and exec as 10001: all four sets zero, `NoNewPrivs` 1, a setuid-root binary gains nothing; an exec naming no user is root with six |
| DP2 seccomp | **Run**, revision 2 profile | Default allows userns and `keyctl`; revision 2 refuses both, keeps `io_uring_*` at `ENOSYS`; `npm install`, `pip install` and root `apt-get install` work (the `apt-get` row installed nothing new: `jq` is in the image; re-run in the D0 plan) |
| DP3 nomap | **Run** (fresh volume only) | Accepted through the compat API; root lands on host uid 100000. The unprobed case (C6.2) is a future probe |
| DP4 AppArmor | **Run** | Unavailable rootless; no host change needed to know it |
| DP6 transport | **Run** | Read-only bind connect works as 10001; re-created socket seen; `EROFS`; only `lo`; `ENETUNREACH`; another host user refused |
| DP7 slice, memory and CPU part | **Run** | Named slice works rootless; memory and CPU weight set without root; `io.weight` absent |
| DP1 rootless part | **Run** | Both size options refused on ext4 |
| DP8 layer commit, timing | **Run** (ordinary network) | install 38 s, commit 2 s, start from layer 3.5 s |
| H4 Docker-made socket (egress verify 1) | **Run** | A socket made by uid 1002 in a Docker container is reached by 10001 in a rootless Podman container; re-created, seen without a restart; removed, fails at once |
| H5 reads (egress verify 6) | **Run** | Core on three bridges (172.20/16, 172.22/16, 172.23/16); no IPv6 but loopback; `postgres`, `sandbox`, `core` resolve to bridge addresses; `host.docker.internal` does not resolve; the host's LAN address absent |
| D0's remaining runs | **Run** (D0 plan, Evidence) | the seal suite passes with the profile in both builders; `dotnet` restore, build and run pass in the SDK image |
| DP8 through the socket | Right after E1 | container-only |
| DP6 egress items 2-5 with the real forwarder (egress 182-184) | At E1 build | container-only |
| UP1-UP5 (restic) | Can run now | container-only in a throwaway volume, as undo 168-176 says; not run here |
| nomap's unprobed case (C6.2 a-c) | Only if nomap is planned | container-only |

**Host change, needs Jeff's go.** Each is reversible; none touches the running stack unless stated.

| # | When | Commands | Risk | Rollback |
|---|---|---|---|---|
| H1 | Before C4.3 goes into README or setup, and before H6, D6 or W2. Not needed for D0-D5. Cheap; can run early | `sudo apt-get install -y xfsprogs`; `sudo fallocate -l 8G /var/tmp/dws-probe-xfs.img`; `sudo mkfs.xfs -q /var/tmp/dws-probe-xfs.img`; `sudo mkdir /mnt/dws-probe-xfs`; `sudo mount -o loop,prjquota /var/tmp/dws-probe-xfs.img /mnt/dws-probe-xfs`; `sudo install -d -o jeff -g jeff /mnt/dws-probe-xfs/s`; then as the login user with a throwaway store, `R="--root /mnt/dws-probe-xfs/s/root --runroot /run/user/1000/dws-probe"`: `podman save localhost/meshstead-sandbox-runtime:test \| podman $R load`; `podman $R volume create --opt o=size=100m q1`; `podman $R run --rm --storage-opt size=200M <img> df -h /`; `podman $R volume create q2`; `d=$(podman $R volume inspect q2 --format '{{.Mountpoint}}')`; `sudo xfs_quota -x -c "project -s -p $d 4242" -c "limit -p bhard=100m ihard=10000 4242" /mnt/dws-probe-xfs`; `podman $R run --rm -v q2:/w <img> sh -c 'df -h /w; dd if=/dev/zero of=/w/f bs=1M count=200; echo rc=$?'`; an inode flood with `touch` in a loop | Low: an 8 GB file on the root filesystem (76 % used), the xfs module loads, one loop device. The deployment is not touched | `podman $R system reset -f`; `sudo umount /mnt/dws-probe-xfs`; `sudo rm /var/tmp/dws-probe-xfs.img`; `sudo rmdir /mnt/dws-probe-xfs`; `sudo apt-get remove -y xfsprogs` |
| H6 | A deployment choice, not a probe (Q4). No plan waits on it | Stop the sandbox; make an XFS loop file with `prjquota` (size the owner picks; 217 GB is free today); move the sandbox user's Podman storage onto it; fstab entry; start the sandbox | Medium: downtime for workspaces | Stop the sandbox, move the storage back, remove the fstab line and the file |
| H5 load | At E1's build | 1 GB and 500 connections through the relay, against a throwaway stack | Needs a throwaway stack | Stop it |
| H2 | Multi-team tier only (W3). Wait | `sudo mkdir -p /etc/systemd/system/user@.service.d`; `printf '[Service]\nDelegate=cpu cpuset io memory pids\n' \| sudo tee /etc/systemd/system/user@.service.d/delegate.conf`; `sudo systemctl daemon-reload`; prove on the login user: `sudo systemctl restart user@1000.service`; read `cgroup.controllers`; a container under `--cgroup-parent=dws-probe.slice`; `systemctl --user set-property --runtime dws-probe.slice IOWeight=20`; read `io.weight` | Medium: restarting `user@1000` ends that user's user services. Applying it to the sandbox user restarts its Podman socket and so the running sandbox: not part of the probe | Remove the file and directory; `daemon-reload`; restart `user@1000` |
| H3 | Multi-team tier only (W4). Wait | `sudo apt-get install -y runsc`; `podman --runtime /usr/bin/runsc run --rm --network none <img> true`; the seal suite and a timed `npm install` and build under it | Low; the packaged version is from 2024-07 | `sudo apt-get remove -y runsc` |

H4 and the reads of H5 were run in this revision (below). Not needed: loading an AppArmor profile as root.

## 4. Probe results

All commands ran over `ssh jeff@10.0.0.11` (as `.superpowers/remote-test.sh` reaches the host), as the login user, in
that user's rootless Podman with the image `localhost/meshstead-sandbox-runtime:test` already in its store, except
H4 (one throwaway container on the host's Docker daemon, from the local `node:24-alpine` image) and H5 (read-only
`docker exec` and `docker inspect` of the running core). Throwaway names began `probe-dws-` or `probe-h4-`; every
container, volume, image, socket, slice drop-in and probe directory was removed afterwards (checked: zero left). No
host configuration was changed; nothing ran as the sandbox user; the running containers were only read. `sudo -n`
was used twice, only to run a read as the unprivileged `nobody` user. Output is verbatim except where cut with "…".

### Host facts (read-only)

```
$ cat /etc/os-release | head -4; uname -r; nproc; podman --version; command -v crun runc runsc krun
PRETTY_NAME="Ubuntu 26.04.1 LTS" … VERSION_ID="26.04"
7.0.0-43-generic
24
podman version 5.7.0
/usr/sbin/runc
$ runc --version | head -1
runc version 1.4.0-0ubuntu1
$ podman info --format '…'
ociRuntime=runc runc version 1.4.0-0ubuntu1
cgroupManager=systemd cgroupVersion=v2 controllers=[cpu memory pids]
graphDriver=overlay graphRoot=/home/jeff/.local/share/containers/storage
rootless=true apparmor=false seccomp=true seccompProfile=/usr/share/containers/seccomp.json selinux=false
networkBackend=netavark pasta=/usr/bin/pasta
$ cat /sys/fs/cgroup/cgroup.controllers
cpuset cpu io memory hugetlb pids rdma misc dmem
$ cat /sys/fs/cgroup/user.slice/user-{1000,1002}.slice/user@*.service/cgroup.controllers
user 1000: cpu memory pids
user 1002: cpu memory pids
$ ls -la /etc/systemd/system/user@.service.d/
ls: cannot access '/etc/systemd/system/user@.service.d/': No such file or directory
$ systemctl show user@1002.service -p Delegate -p DelegateControllers
Delegate=yes
DelegateControllers=cpu memory pids
$ findmnt -T /home/meshstead-sandbox -o TARGET,SOURCE,FSTYPE,OPTIONS; df -h /home/meshstead-sandbox
/      /dev/nvme0n1p2 ext4   rw,relatime
/dev/nvme0n1p2  937G  673G  217G  76% /
$ grep -w xfs /proc/filesystems; dpkg -l xfsprogs | tail -1
un  xfsprogs       <none>       <none>       (no description available)
$ sysctl kernel.apparmor_restrict_unprivileged_userns kernel.io_uring_disabled kernel.unprivileged_bpf_disabled \
    kernel.perf_event_paranoid vm.unprivileged_userfaultfd
kernel.apparmor_restrict_unprivileged_userns = 1
kernel.io_uring_disabled = 0
kernel.unprivileged_bpf_disabled = 2
kernel.perf_event_paranoid = 4
vm.unprivileged_userfaultfd = 0
$ cat /sys/module/apparmor/parameters/enabled; ls /etc/apparmor.d/ | grep -E 'podman|runc|crun|passt|pasta'
Y
crun  podman  runc  usr.bin.passt  usr.bin.pasta
$ apt-cache policy libkrun1 crun runsc | grep -E '^[a-z]|Candidate'; ls -l /dev/kvm
crun:   Candidate: 1.21-1ubuntu3
runsc:  Candidate: 0.0~20240729.0-7
crw-rw----+ 1 root kvm 10, 232 Nov 11 18:52 /dev/kvm
```

### DP0: capabilities of a root exec and a 10001 exec

The failing shape (container user 10001):

```
$ podman create --name probe-dws-caps --user 10001:10001 --network none --cap-drop ALL \
    --cap-add CHOWN,DAC_OVERRIDE,FOWNER,FSETID,SETUID,SETGID --security-opt no-new-privileges --init $IMG tail -f /dev/null
$ podman inspect probe-dws-caps --format 'CapAdd={{.HostConfig.CapAdd}} CapDrop={{.HostConfig.CapDrop}} Effective={{.EffectiveCaps}} Bounding={{.BoundingCaps}}'
CapAdd=[] CapDrop=[CAP_KILL CAP_NET_BIND_SERVICE CAP_SETFCAP CAP_SETPCAP CAP_SYS_CHROOT] Effective=[CAP_CHOWN CAP_DAC_OVERRIDE CAP_FOWNER CAP_FSETID CAP_SETGID CAP_SETUID] Bounding=[…same six…]
compat API (GET /v1.41/containers/…/json): CapAdd= [] CapDrop= ['KILL', 'NET_BIND_SERVICE', 'SETFCAP', 'SETPCAP', 'SYS_CHROOT']
$ podman exec -u 0 probe-dws-caps grep -E '^(Uid|CapInh|CapPrm|CapEff|CapBnd|CapAmb|NoNewPrivs)' /proc/self/status
Uid: 0 0 0 0   CapInh: 0000000000000000   CapPrm: 00000000000000db   CapEff: 00000000000000db
CapBnd: 00000000000000db   CapAmb: 0000000000000000   NoNewPrivs: 1
$ podman exec probe-dws-caps grep … /proc/self/status          # the container's own user, 10001
Uid: 10001 10001 10001 10001   CapInh: 00000000000000db   CapPrm: 00000000000000db   CapEff: 00000000000000db
CapBnd: 00000000000000db   CapAmb: 00000000000000db   NoNewPrivs: 1
# probe-dws-caps5: created with the same command as probe-dws-caps (user 10001:10001, the six added)
$ podman exec -u 10001:10001 probe-dws-caps5 grep -E '^(CapPrm|CapEff|CapAmb)' /proc/self/status
CapPrm: 00000000000000db   CapEff: 00000000000000db   CapAmb: 00000000000000db
$ podman exec probe-dws-caps /usr/local/bin/suidcat /proc/self/status | grep -E '^(Uid|CapEff|CapPrm)'  # setuid-root copy of cat
Uid: 10001 10001 10001 10001   CapPrm: 00000000000000db   CapEff: 00000000000000db
$ podman exec probe-dws-caps sh -c 'find / -xdev -writable 2>/dev/null | grep -v -E "^/(proc|sys|workspace|tmp|dev/shm)(/|$)"'
/run/lock
/var/lock
/var/tmp
```

The working shape (container user `0:0`), re-run in revision 2 with the revision 2 seccomp profile:

```
$ podman run -d --name probe-dws-w --user 0:0 --network none --cap-drop ALL \
    --cap-add CHOWN,DAC_OVERRIDE,FOWNER,FSETID,SETUID,SETGID --security-opt no-new-privileges --init <seccomp> $IMG tail -f /dev/null
$ podman exec -u 10001:10001 probe-dws-w grep -E '^(Uid|NoNewPrivs|CapInh|CapPrm|CapEff|CapBnd|CapAmb)' /proc/self/status
Uid:	10001	10001	10001	10001
CapInh:	0000000000000000
CapPrm:	0000000000000000
CapEff:	0000000000000000
CapBnd:	00000000000000db
CapAmb:	0000000000000000
NoNewPrivs:	1
$ podman exec -u 0 probe-dws-w sh -c 'cp /bin/cat /usr/local/bin/suidcat && chmod 4755 /usr/local/bin/suidcat'
$ podman exec -u 10001:10001 probe-dws-w /usr/local/bin/suidcat /proc/self/status | grep -E '^(Uid|CapPrm|CapEff)'
Uid:	10001	10001	10001	10001
CapPrm:	0000000000000000
CapEff:	0000000000000000
$ podman exec probe-dws-w grep -E '^(Uid|CapEff)' /proc/self/status        # no user named: the fail-open case
Uid:	0	0	0	0
CapEff:	00000000000000db
```

From revision 1, the same shape through the compat API and the main process:

```
compat API, POST /containers/…/exec {"User":"10001:10001"}:  CapEff: 0000000000000000  CapAmb: 0000000000000000
compat API, {"User":"0:0"}:                                   CapEff: 00000000000000db  CapAmb: 0000000000000000
# probe-dws-caps6: podman run -d --name probe-dws-caps6 --user 0:0 --network none --cap-drop ALL \
#   --cap-add CHOWN,DAC_OVERRIDE,FOWNER,FSETID,SETUID,SETGID --security-opt no-new-privileges --init $IMG tail -f /dev/null
$ podman exec -u 10001:10001 probe-dws-caps6 sh -c '<list each process: comm, uid, CapEff>'
podman-init uid=0 eff=00000000000000db
tail uid=0 eff=00000000000000db
sh uid=10001 eff=0000000000000000
$ podman exec -u 10001:10001 probe-dws-caps6 sh -c 'kill -0 1; echo rc=$?'
sh: 1: kill: Operation not permitted
rc=1
```

Also tried: `setpriv --inh-caps=-all --ambient-caps=-all --bounding-set=-all` in the 10001-user container fails
("apply bounding set: Operation not permitted"); without `--bounding-set` it clears all three sets. Not chosen: the
`0:0` shape needs no wrapper. Control (sealed flags, no `--cap-add`): root and 10001 execs both `CapEff:
0000000000000000`. Engines probed: Podman 5.7.0 with runc 1.4.0 only.

### DP2: seccomp

`sysprobe.py` calls each syscall with harmless arguments and prints the errno; `cloneprobe.py` tries
`clone(CLONE_NEWUSER|SIGCHLD)` first in a fresh process, then a fork, a thread and a subprocess; `unshareok.py` calls
`unshare(CLONE_FS)`. The revision 2 profile is built from Podman's default by `mkprofile2.py`: it removes `clone`,
`clone3`, `unshare`, the `io_uring_*` calls and the denied names from every allow rule; denies `setns bpf userfaultfd
keyctl add_key request_key perf_event_open mount umount umount2 fsopen fsconfig fsmount fspick open_tree move_mount
mount_setattr pivot_root` with `EPERM`; allows `clone` and `unshare` only when `flags & 0x10000000 == 0`; answers
`clone3` with `ENOSYS` (errno 38); leaves `io_uring_*` to the default action (`ENOSYS`). Flags: `--rm --network none
--read-only --cap-drop ALL --security-opt no-new-privileges --user 10001:10001`.

```
== container as 10001, Podman default profile (revision 1 run)
unshare(CLONE_NEWUSER)     ALLOWED (returned 0)
io_uring_setup             refused ENOSYS
bpf(MAP_CREATE)            refused EPERM
userfaultfd                refused EPERM
keyctl(GET_KEYRING_ID)     ALLOWED (returned 465623418)
perf_event_open            refused EPERM
mount(tmpfs)               refused EPERM
fsopen(tmpfs)              refused EPERM
== default profile, fresh process (cloneprobe.py)
clone(CLONE_NEWUSER) ALLOWED
== default profile names (python read of /usr/share/containers/seccomp.json)
defaultAction SCMP_ACT_ERRNO defaultErrnoRet 38
unshare [ALLOW]  clone [ALLOW]  clone3 [ALLOW]  io_uring_setup []  keyctl [ALLOW]  mount [ALLOW]  fsopen [ALLOW]
userfaultfd [ERRNO]  bpf [ALLOW only with CAP_SYS_ADMIN or CAP_BPF]  perf_event_open [ALLOW only with CAP_PERFMON]

== revision 2 profile, 10001
profile written: 18 names EPERM; clone and unshare filtered on CLONE_NEWUSER; clone3 and io_uring_* ENOSYS
unshare(CLONE_NEWUSER)     refused ENOSYS
io_uring_setup             refused ENOSYS
bpf(MAP_CREATE)            refused EPERM
userfaultfd                refused EPERM
keyctl(GET_KEYRING_ID)     refused EPERM
perf_event_open            refused EPERM
mount(tmpfs)               refused EPERM
fsopen(tmpfs)              refused EPERM
clone(CLONE_NEWUSER)       refused ENOSYS
thread create              works
clone(CLONE_NEWUSER) refused ENOSYS
fork works
thread works
subprocess: 0
unshare(CLONE_FS) works
== revision 2 profile: real installs, as 10001 on a workspace volume, ordinary network
$ podman run … -e HOME=/workspace -w /workspace -v probe-dws-ws:/workspace <seccomp> $IMG sh -c 'npm init -y >/dev/null && npm install --no-audit --no-fund express@4.21.2 2>&1 | tail -1; node -e "require(\"express\"); console.log(\"express loads\")"'
added 69 packages in 2s
express loads
$ podman run … $IMG sh -c 'python3 -m venv /workspace/.venv && /workspace/.venv/bin/pip install -q requests==2.32.3 2>&1 | tail -1; /workspace/.venv/bin/python -c "import requests; print(\"requests\", requests.__version__)"'
requests 2.32.3
== revision 2 profile: root apt-get install with the six capabilities
$ podman run --rm --cap-drop ALL --cap-add CHOWN,DAC_OVERRIDE,FOWNER,FSETID,SETUID,SETGID --security-opt no-new-privileges --user 0:0 <seccomp> $IMG \
    sh -c 'export DEBIAN_FRONTEND=noninteractive; apt-get update -qq …; apt-get install -y -qq --no-install-recommends jq …; echo "apt-get install rc=$?"; jq --version'
apt-get install rc=0
jq-1.7
```

(`jq` is already in the runtime image, so this install was a no-op; the D0 plan's Evidence E4 installs packages that
are not.)

(A `chown 10001:10001 /workspace` run before the installs, as root with every capability dropped, printed
"Operation not permitted"; the installs worked anyway because the new volume took its owner from the image's
`/workspace`.) Revision 1's profile, which denied `unshare` whole and set `io_uring_*` to `EPERM`, also ran node
workers, `npm --version`, `git init`, and the apt and dpkg banners. Through the compat API: `SecurityOpt
["no-new-privileges", "seccomp=<host path>"]` created and started (204), the container refused `unshare(NEWUSER)`,
and inspect showed `SecurityOpt=[no-new-privileges seccomp=<host path>]`; `seccomp=<the profile's JSON text>` failed
with `{"cause":"file name too long","message":"container create: opening seccomp profile failed: open {\n
\"defaultAction\": …`.

### DP3: `--userns=nomap` (fresh volume only)

```
nomap container 1 create+start: 0.19 s
nomap container 2 create+start: 0.16 s
default-mapping container create+start: 0.18 s
$ podman exec probe-dws-nomap1 sh -c 'id; cat /proc/self/uid_map; touch /workspace/made-by-root'
uid=0(root) gid=0(root) groups=0(root)
         0          1      65536
host owner of a file the nomap root made in the volume: 100000:100000  (the login user is 1000; its sub-uids start at 100000)
$ podman exec probe-dws-keep cat /proc/self/uid_map      # default mapping
         0       1000          1
         1     100000      65536
compat API create with HostConfig.UsernsMode "nomap": {"Id":"62e6dd90…","Warnings":[]}
```

Revision 1 also reported "no extra storage" from `du -sm ~/.local/share/containers/storage/overlay` before and after.
That command could not read the overlay `work/work` directories (permission denied), and the store may already have
held a nomap container; the figure is not evidence and is withdrawn. Whether nomap copies the image on this kernel is
open (C6.2 c).

### DP4: AppArmor

```
$ podman run --rm --network none $IMG cat /proc/self/attr/apparmor/current
runc (unconfined)
$ podman run --rm --network none --security-opt apparmor=containers-default-0.66.0 $IMG cat /proc/self/attr/apparmor/current
Error: apparmor profile "containers-default-0.66.0" specified, but Apparmor is not enabled on this system
```

### DP6: the socket transport (listener run by the login user)

Host side: `<dir>` mode 0700, `<dir>/<key>` 0755, a Python listener at `<dir>/<key>/egress.sock` mode 0666, with
the longest key shape (`p-` + 32 hex + `-` + 32 characters, 67 in all). Container: sealed flags plus the proposed
seccomp profile and `-v <dir>/<key>:/run/meshstead:ro`. `sockclient.py` connects, lists interfaces, tries
`1.1.1.1:443` and a write in `/run/meshstead`.

```
== first connect (generation 1)
socket: gen 1 got hello from uid 10001
interfaces: ['lo']
tcp 1.1.1.1:443: ENETUNREACH
write in /run/meshstead: EROFS
== host re-creates the socket (generation 2) without touching the container
socket: gen 2 got hello from uid 10001
== inspect of the bind
Mounts=[…,{"Type":"bind","Source":"/home/jeff/probe-dws/egress/p-0123…2345","Destination":"/run/meshstead","Driver":"","Mode":"","Options":["rbind"],"RW":false,"Propagation":"rprivate"}]
Binds=[…,"/home/jeff/probe-dws/egress/p-0123…2345:/run/meshstead:ro,rprivate,rbind"]
== another host user (nobody) cannot reach the socket through the 0700 parent
PermissionError: [Errno 13] Permission denied
== path lengths for the longest key (67 chars)
26 bytes: /run/meshstead/egress.sock
101 bytes: /run/meshstead-egress/<key>/egress.sock
133 bytes: /home/meshstead-sandbox/.local/share/meshstead/egress/<key>/egress.sock
== start time, 5 runs each, median
sealed: 313 ms
sealed+socket+seccomp: 266 ms
default network (pasta): 340 ms
== exec latency in a warm container, median of 5
exec: 225 ms
```

The host path can exceed the 108-byte limit; that matters only for whatever binds or connects by path on the host
side. The service binds under a short path of its own (or by a directory descriptor); Podman only needs the directory
as a bind source.

### H4: the socket made from Docker as the sandbox uid (egress verify 1)

The shape of the real service: a Docker container as `--user 1002:1002` (the sandbox user's uid), no network, the
key directory bind-mounted at `/e`, a Node listener at `/e/egress.sock` set to 0666. A rootless Podman container
(sealed flags, user 10001) mounts the same directory read-only at `/run/meshstead`.

```
$ docker run -d --name probe-h4-srv1 --user 1002:1002 --network none -v $B/egress/$KEY:/e node:24-alpine node -e "$SRV" 1
listening
$ ls -ln $B/egress/$KEY
srw-rw-rw- 1 1002 1002 0 Nov 17 00:08 egress.sock
-- rootless Podman container, as 10001, connects:
gen 1 uid 1002 got hello from 10001
== the Docker side is replaced and re-creates the socket; the Podman container is not touched
ConnectionRefusedError: [Errno 111] Connection refused        # between the two Docker containers
-- after re-creation:
gen 2 uid 1002 got hello from 10001
== the socket removed by the Docker side: the container fails fast
FileNotFoundError: [Errno 2] No such file or directory
```

Both Docker containers and the Podman container were removed and the directory deleted (checked: zero `probe-h4`
containers in either engine).

### H5, reads only (egress verify 6): the running core container

Read with `docker exec porchlight-core-1` (files under `/proc` and `/sys`, and `getent`) and `docker inspect`;
nothing was changed and no environment was printed. No load test was run.

```
== interfaces: eth0 eth1 eth2 lo
local IPv4 addresses (fib_trie, /32 host): 127.0.0.1 172.20.0.2 172.22.0.2 172.23.0.3
== IPv4 routes (/proc/net/route)
eth0	00000000	010014AC	0003 …   # default via 172.20.0.1
eth0	000014AC	00000000	0001 …   # 172.20.0.0/16
eth2	000016AC	00000000	0001 …   # 172.22.0.0/16
eth1	000017AC	00000000	0001 …   # 172.23.0.0/16
== IPv6 addresses and routes
00000000000000000000000000000001 01 80 10 80       lo
--
00000000000000000000000000000001 80 … lo        (loopback only; no IPv6 route)
== names (getent ahosts)
postgres -> 172.22.0.3
sandbox -> 172.23.0.2
localhost -> 127.0.0.1
localhost. -> 127.0.0.1
host.docker.internal ->
host.containers.internal ->
core -> 172.20.0.2
== the host's LAN address in the container's local table?
0
== networks (docker inspect)
porchlight_db 172.22.0.2
porchlight_default 172.20.0.2 gw=172.20.0.1
porchlight_sandbox 172.23.0.3
sandbox: porchlight_sandbox 172.23.0.2
postgres: porchlight_db 172.22.0.3
```

For E1: the core's own subnets (all inside 172.16/12) and the default bridge's gateway (172.20.0.1, the host side of
the bridge) are what the connector floor's "subnets of the core's own interfaces" must cover; `core` resolves too.

### DP7: a named slice, rootless

```
$ podman run -d --name probe-dws-slice --cgroup-parent=probe-dws.slice --memory 128m --cpus 0.5 --network none $IMG tail -f /dev/null
CgroupPath=/user.slice/user-1000.slice/user@1000.service/probe.slice/probe-dws.slice/libpod-4784….scope
slice controllers: cpu memory pids
slice memory.max: max  cpu.weight: 100  io.weight: cat: …/probe-dws.slice/io.weight: No such file or directory
$ systemctl --user set-property --runtime probe-dws.slice MemoryMax=512M CPUWeight=20 IOWeight=20
after: memory.max=536870912 cpu.weight=20 io.weight=cat: …/io.weight: No such file or directory
```

The runtime drop-ins this wrote (`/run/user/1000/systemd/user.control/probe-dws.slice.d/50-*.conf`) were removed,
the user manager reloaded and the probe slices stopped.

### DP1, rootless part; and the tmp mounts

```
$ podman run --rm --storage-opt size=100M --network none $IMG true
Error: configure storage: storage option overlay.size and overlay.inodes only supported for backingFS XFS. Found extfs
$ podman volume create --opt o=size=100m probe-dws-sizevol
Error: volume options size and inodes not supported. Filesystem does not support Project Quota
$ podman run --rm --network none -v probe-dws-dfvol:/workspace $IMG df -h /workspace | tail -1
/dev/nvme0n1p2  937G  674G  216G  76% /workspace
$ podman run --rm --network none --read-only --user 10001:10001 --tmpfs /tmp:rw,noexec,nosuid,nodev,size=64m --shm-size 64m $IMG \
    sh -c 'cp /bin/true /tmp/t && /tmp/t; echo "exec in /tmp rc=$?"; grep -E " /(tmp|dev/shm) " /proc/mounts'
sh: 1: /tmp/t: Permission denied
exec in /tmp rc=126
tmpfs /tmp tmpfs rw,nosuid,nodev,noexec,relatime,size=65536k,uid=1000,gid=1000,inode64 0 0
shm /dev/shm tmpfs rw,nosuid,nodev,noexec,relatime,size=65536k,uid=1000,gid=1000,inode64 0 0
```

### DP8: a package layer committed from a fresh container (timing only; ordinary network, not the guarded path)

```
$ podman run --name probe-dws-layer --userns=nomap --user 0:0 --cap-drop ALL \
    --cap-add CHOWN,DAC_OVERRIDE,FOWNER,FSETID,SETUID,SETGID --security-opt no-new-privileges $IMG \
    sh -c 'export DEBIAN_FRONTEND=noninteractive; apt-get update -qq >/dev/null && apt-get install -y -qq --no-install-recommends ffmpeg …'
install rc=0
/usr/bin/ffmpeg
live install (fresh container, apt-get update + ffmpeg): 38 s
$ podman commit -q probe-dws-layer localhost/probe-dws-layer:ffmpeg
commit: 2 s
$ podman image inspect localhost/probe-dws-layer:ffmpeg --format 'layer image size: {{.Size}} bytes, layers: {{len .RootFS.Layers}}'
layer image size: 842322070 bytes, layers: 7
$ podman run --rm --userns=nomap --network none --user 10001:10001 localhost/probe-dws-layer:ffmpeg sh -c 'ffmpeg -hide_banner -version | head -1'
ffmpeg version 7.1.5-0+deb13u1 Copyright (c) 2000-2026 the FFmpeg developers
start from the layer image with no network, run ffmpeg: 3493 ms
```

The image size is from `podman image inspect` (the base image is 380 MB in `podman images`). Overlay-directory
figures from `du -sm` were also taken but could not read the `work/work` directories, so they are not reported. This
run used nomap; D1's layer build uses the default mapping (C6.2).

## 5. Open questions for Jeff

- **Q1. The read-only TLS proxy.** Is it still required for multi-team installs, and does the single-host tier still
  "adopt the TLS proxy when it is built" (dev 486-487)? Dev owner decision 3 makes it required (dev 485-487) and goal
  5 promises that private data does not leave by default (dev 40-41); the later egress rulings ("we can't hamstring
  the sandbox", egress 5-6) and its "no Limited level" reasoning (egress 216-217) point the other way, and egress's
  shared-room floor already covers other people's words. No single-host slice needs the answer; W1 waits on it.
  Default until answered: the dev decision stands for the multi-team tier, and the single-host tier does not adopt it
  by default.
  **Decided by Jeff, 2026-11-17: the default stands.** The read-only TLS proxy stays required for multi-team installs
  (W1 builds it, in its own design) and the single-host tier does not adopt it by default; it could later be an opt-in
  admin setting, which is not planned.
- **Q2. The 7-day deletion grace** (dev settled 10, "live use") is reversed by C5.1: archive is the reversible path,
  delete is immediate, the download guard stops at 2 GiB, and after a delete the only way back is the nightly
  backup, which is optional, for its 14 nights. Default: accept, with C5.1's wording.
  **Decided by Jeff, 2026-11-17: accepted** ("I think this is probably okay").
- **Q3. Servers keep the way out open** (C2.3): in a dev room with a running server, the network stays open between
  commands for up to the idle period, and up to the maximum age under a polled preview. Egress accepted a reverse
  shell "while a command runs". Default: accept as the owner's dial, with the line added to egress's accepted list
  and to the shared-room acknowledgement.
  **Decided by Jeff, 2026-11-17: yes**, declared dev servers count as "in flight".
- **Q4. The dedicated filesystem.** Dev owner decision 2 says a dedicated sandbox filesystem "now" (dev 483); this
  document makes it H6, a deployment choice, and every slice only warns. **Decided (default; Jeff can override):**
  the first dev slice may run on storage that shares Postgres's filesystem, with a warning, because the risk is the
  owner's own disk (his dial) and the command-side floor (C4.1) ships first. Listed here because it changes the
  wording of an owner decision.
- **Q5. nomap:** resolved by C6.2 (it stays in the multi-team tier, behind its own probes).

Host changes are not questions: H1, H6, H5's load test, H2 and H3 are listed above for a go.

## 6. What to delete or simplify

- **Dev build step 7**, the package-host allowlist, the port 80/443 rule and the TLS server-name check (C2.1).
- **The forwarder that 10001 cannot signal** (C1.1), and **the fallback network transport** with its per-workspace
  proxy and network clean-up (C1.5).
- **Reseal by container recreation** when network goes off, and two meanings of "network off" (C1.3).
- **The 7-day deletion grace** and the **"flagged for cleanup" state** (C5.1-2).
- **AppArmor** from dev §5, step 11 and the probe list (C8.2); **krun** from the runtime option (C8.3).
- **A separate seccomp profile for dev**, and **a host step to install it**: one embedded profile the service writes
  (C8.1).
- **nomap from the first tier** (C6.2).
- **A second host step for quotas**: the dedicated filesystem would be XFS with `prjquota` from the start (C4.3,
  provisional on H1).
- **A new cgroup delegation step or README edit** (C6.5).
- **The concurrency queue and the per-person rule** in the single-host tier (C6.4).
- **The package-set cap** (C4.6).
- **A second free-space rule**, and any attempt to tell from a command's text whether it frees space (C4.1).
- **Service templates** in the servers slice: declared servers plus the prompt line about `.services` are enough for a
  first slice; templates when a second service is asked for.
- **The drift report**: multi-team tier, with the audit log.
- **D1's replay**, if DP8 passes through the socket; otherwise it goes in D5.
- **Package state in the sandbox service**: the core owns it (C3.1).
- **Two lists numbered P1…**: prefixed DP and UP.
- **H2 and H3** from any single-host plan: nothing in D0-D6 uses them.
- Not deletable: the loud "missing packages" result (still needed when neither layer nor network is there), the
  maximum age (a preview polled by an open tab would otherwise keep a workspace awake), the shared-room
  acknowledgement and the network-off preview CSP (floors for other people's words), and the dev self-check (C6.1).

## Edits the source specs need once this is accepted

Listed, not made here. **First, before E1 is planned:** egress 38-44 (the mount in every workspace container, the two
sockets), 86-87 (network off as refusal plus cut relays, no reseal), 111-113 (the sealed and workspace profiles, and
the mount allowed by `nothing_of_the_host_or_the_core_is_mounted` in the workspace profile), the "What Jeff accepts"
list (egress 220-231) and the shared-room acknowledgement (egress 24-25) for C2.3, and the prompt head (egress
133-139) for C2.4. Then: dev 59-63 (the sealed profile changes, C1.3), 109-111 and 138-139 (the two exec shapes and
the self-check, C6.1), 165-167 (C9), 172 (C3.1), 228-249 (C8, nomap's tier, and dev 247's `io_uring_setup` test, which stays `ENOSYS`), 256-259 and 462 (C2.1), 278-290
(C1), 326-327 (C11), 376-383 (C6.4), 409-416 (C5), 437-447 (DP numbering and results), 451-475 (this build order),
483-487 and 496-510 (owner and settled points touched by C2, C5, C6 and Q4), 521 (C3.1), and "home" / "workplace"
tier throughout; undo 121-122 (C3.2) and 140-144 (C10: decided 2 is reversed until D2). No README or code edit
(C6.5).

**Status, 2026-11-18:** the "first, before E1" edits to egress are made (egress revision 3, each marked with its conflict), and E1
is planned in `docs/superpowers/plans/2026-11-18-egress-e1.md`. The plan departs from C1.3 in two places, both listed in
egress's top block, items (d) and (e):
- C1.3 removes `egress.sock` when network goes off. The plan keeps the socket and has the core refuse at once instead, which
  fails as fast.
- C1.3 has the service refuse a workspace's connections. In the plan only the core decides, and the service forwards.

Also, from the plan's revision 2: a shared room is off whatever its member count, so the second-person cut is gone. The edits
to dev and undo listed above are still to be made, before D1 is planned.
