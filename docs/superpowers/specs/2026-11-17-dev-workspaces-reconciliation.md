# Meshstead: dev workspaces, reconciled with sandbox egress and workspace undo

Date: 2026-11-17. Revision 1, not yet reviewed. Docs only: nothing here is built.

**Inputs.** `2026-11-12-dev-workspaces-design.md` ("dev"), `2026-11-16-sandbox-egress-design.md` ("egress"),
`2026-11-16-workspace-undo-design.md` ("undo") and its review 1, and where they touch sandbox, workspaces or disk:
`2026-11-12-deployment-and-distribution-design.md` ("deploy"), `2026-11-12-event-retention-design.md` ("retention"),
`2026-11-12-chat-and-room-lifecycle-design.md` ("lifecycle"). Code read on `origin/dev` 760e7c5. Neither egress E1
nor undo milestone 1 is on `dev` (no `egress.sock`, `PYTHONNOUSERSITE` or "nearly full" text in `src/`; the seal still
expects four variables, `SealFlags.cs:39`, `:131-134`). Probes were run on the test host (Ubuntu 26.04.1, kernel
7.0, rootless Podman 5.7.0 with runc 1.4.0, 24 cores, 28 GB), in the login user's own rootless Podman, never the
sandbox user's; results are in "Probe results" below.

Every resolution here is **Decided (default; Jeff can override)** under the standing rules: the owner's own risk is
the owner's dial; fixed floors only for other people's privacy and for secrets; usability counts as much as
security; few concepts, small slices, one primitive over special cases; neutral scope words (org, circle, room,
person, team).

**One naming fix first.** Dev and undo both number their checks P1, P2, …. From here on dev's are **DP1–DP7** and
undo's **UP1–UP5**. This document adds **DP0** (capabilities) and **DP8** (package-layer commit).

## 1. Conflicts and overlaps

### C1. Transport: one socket directory, and who guards it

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
     forwarder is; the boundary is the far end (the core decides and dials, egress 51-53), and install requests are
     validated by the service. A replaced forwarder can only misroute that workspace's own traffic.
  2. **One directory, two sockets, one mount.** `/run/meshstead/egress.sock` (egress's parser, unchanged) and
     `/run/meshstead/control.sock` (the service's own operations: install, server state, the preview tunnel). The
     egress parser never sees anything but proxy requests.
  3. **Network off is "egress.sock is absent, and open relays are cut"**, not "the container is recreated". The
     probe shows a container sees a socket the host re-creates, without restarting, and cannot plant its own (the
     mount is read-only: `EROFS`). For dev containers this is required (servers survive a toggle). Egress E1 should
     adopt it too, so there is one rule: every container that may ever have network mounts its own directory; the
     sealed profile (scheduled checks, egress 125-126) keeps no mount at all. If E1's plan keeps the reseal, dev
     uses socket presence and the difference is written down once in the seal.
  4. **The fallback network is deleted** from dev §6 and from the DP6 row: the transport is proved on a laptop
     (egress 58-60) and on the test host (DP6 below).
  5. The **preview tunnel connects out** from the container to `control.sock` (a persistent multiplexed
     connection), because the mount is read-only and the container cannot listen in it.

### C2. Egress default and the per-room toggle

- **Where.** Dev home tier: "Today's gate: an allowlist of package hosts, public addresses only, ports 80 and 443,
  with the TLS server name checked" and a per-room toggle to turn network off (dev 256-259; owner decision 3, dev
  485-487; settled 2, dev 498; build step 7, dev 462). Egress: public internet on, any TCP port but 25, no allowlist,
  no card (egress 22, 33, 66); a room with more than one person starts sealed and an admin turns it on with a fixed
  acknowledgement (egress 23-26); one org switch (egress 27); egress replaces dev step 7 (egress 127-128, 236).
  Egress cuts relays when the last in-flight command ends (egress 86-87); dev's declared servers run between
  commands (dev 358-361). Egress's prompt head says "You can't install system packages" (egress 133-139).
- **Conflict.** The home default, the meaning of the toggle, the SNI check, servers that need network between
  commands, and a prompt sentence that is false in a dev room.
- **Decided (default; Jeff can override).**
  1. **Egress is the home tier's network.** Delete dev step 7, the package-host allowlist, the port 80/443 rule and
     the server-name check (with the internet open there is nothing for a mismatched name to bypass). Dev's per-room
     toggle *is* egress's room toggle; no second switch.
  2. **Turning a room to dev does not bypass the shared-room floor.** In a one-person room network is on as egress
     says. In a room with more than one person, the "Turn on dev" dialog shows egress's fixed acknowledgement
     (egress 24-25) as a checkbox in the same dialog; unticked, the room becomes dev with network off and installs
     say why (dev 258-259). This is the floor for other people's words, so it stays fixed.
  3. **A running declared server counts as in flight** for egress's relay rule. It is bounded by dev's idle rule
     (no command and no preview request for the idle period, dev 371-373) and the maximum age (dev 374), so a reverse
     shell cannot outlive the workspace's use by more than the idle period. This is the owner's dial in a one-person
     room and the acknowledged one in a shared room.
  4. **The prompt.** In a dev workspace the dev block replaces egress's sentence "You can't install system
     packages: work with what is there…" with the install instruction and "anything outside `/workspace` is
     rebuilt" (dev 369-370). One cache miss, folded with egress's head change.
  5. The **read-only TLS proxy and write egress stay workplace tier** (dev 261-276; egress 128 agrees) and are out
     of every home slice below. See question Q1.

### C3. What a checkpoint carries

- **Where.** Dev: "The package set id is recorded with each checkpoint and restored with it" (dev 172). Dev §8 and
  settled 5 were already revised to undo's answer: dependency folders kept and restored, `.services` not checkpoint
  state, servers relaunch after a restore (dev 384-387, 501-503; review 1 owner decision 1). Undo: a restic snapshot
  of `/workspace` excluding `.services` (undo 90-95, 151-154); restore removes the container first (undo 118-121);
  the helper always runs the base runtime image (undo 121-122). Undo says nothing of the package set.
  `SealFlags.cs:91` compares the image with the one configured image.
- **Conflict.** A package installed with apt lives outside `/workspace`, so the snapshot does not hold it, and
  egress's remedy for planted things ("undo the turn that planted them", egress 226-227) would not remove it.
- **Decided (default; Jeff can override).**
  1. **The package-set id is a field of the service's checkpoint record**, next to the snapshot id, never inside the
     snapshot. Restoring sets the workspace's package set back to it. Because restore already removes the container,
     the next start uses the restored set (replay in D1, a layer from D4). Undo then removes an apt package its turn
     added, which is what the egress remedy needs.
  2. **The seal's image is per profile** (dev image for dev containers); helpers keep the base runtime image.
  3. **A workspace's helpers use the workspace's user mapping.** With `--userns=nomap` (C6, D1) container uid 10001
     lands on a different host uid than under the default mapping (probe: nomap root is host 100000; default root is
     the sandbox account). A helper with the other mapping would restore owners shifted by one. One rule: every
     container of a workspace, helpers included, uses that workspace's mapping.

### C4. Disk, quota and retention

- **Where.** Dev home tier: a dedicated filesystem for the sandbox's Podman storage "now", a soft per-workspace cap
  measured after commands, a package-set cap (dev 197-206; owner decision 2, dev 483-484); XFS project quotas with a
  root helper later (dev 208-213). Undo: the test host's storage is on the root ext4 filesystem at 75 % (undo 44-47;
  76 % today, probe); an undo target and a 10 % free-space floor (undo 145-150). Egress defers disk quota (egress
  153), yet E1 makes `pip install`, `npm install` and large downloads possible in every scratch workspace. Retention:
  "Checkpoints have no retention of their own" (retention 338). README: "a workspace has no disk quota" (README
  633-634). The usage route already measures a workspace with a bounded walk (`SandboxApi.cs:58`, `UsageArgv.cs`).
- **Conflict.** Two free-space rules about to be written (undo's floor and dev's cap); disk filling becomes easy
  with E1, before any dev slice; two separate host steps for the same filesystem.
- **Decided (default; Jeff can override).**
  1. **One free-space floor**, an admin setting (default 10 % of the sandbox storage filesystem), used by undo
     (undo 149-150) and by commands: below it, new commands and writes are refused with the reason, and deleting
     still works. One number, one wording.
  2. **The soft cap applies to every workspace, not only dev**, since E1 makes scratch workspaces large too. It is
     fairness, not a boundary: one command can write past it before it is measured, and only the filesystem bounds
     that. It ships in D6 (below); until then the floor and the owner's free disk are the protection.
  3. **The dedicated filesystem is XFS mounted with `prjquota` from the start**, by default a loop-mounted file so no
     repartition is needed. One root step instead of two: the same mount later carries project quotas (DP1, W2) and
     undo's deferred reflink path (undo 212). Setup and the health checks warn when storage shares Postgres's
     filesystem; they never block (the owner's dial). Probe: rootless Podman refuses both size options on ext4
     ("Filesystem does not support Project Quota"; "only supported for backingFS XFS").
  4. **Retention item 6 is answered by undo** (count, age and bytes). Nothing else to build.
  5. **One footprint, stated once** on the admin Sandbox page per workspace: files (soft cap) + undo store (target)
     + its package layer (shared).

### C5. Lifecycle and teardown

- **Where.** Dev §9: Stop, Reset (typed room name), Turn off dev; deleting a room schedules the workspace's
  deletion after a 7-day grace; unused workspaces flagged after N days (dev 405-416; settled 10, dev 509-510).
  Lifecycle (built): archiving keeps the workspace, stopped, and Restore brings it back (lifecycle 136-137); deleting
  a room erases its workspace at once, after a confirm with counts, a download-everything zip and the typed room
  name (lifecycle 148-149, 160-170). Retention: a chat delete leaves the workspace unless the private-room option is
  ticked (retention 254-255). Today's idle reap is five minutes (README 616-617; `IdleReaper.cs`). The stop and
  delete routes exist (`SandboxApi.cs:60`, `:62`).
- **Conflict.** Two answers to "a room was deleted by mistake": dev's grace and lifecycle's archive.
- **Decided (default; Jeff can override).**
  1. **Archive is the reversible path; delete stays immediate**, as built. The 7-day grace is deleted. This reverses
     dev settled point 10 in favour of the lifecycle design's guards, which already cover the same worry.
  2. **No "flagged" state.** The admin list sorts by last use and shows "unused for 30 days" as text.
  3. **Reset is an undo point, then a wipe**, so the newest-only undo card brings it back while undo keeps that
     point. If no undo point can be made, Reset says so (undo's lines) and asks before wiping.
  4. **Idle stays per profile:** scratch keeps five minutes; a dev workspace's idle is "no command and no preview
     request" for the dev idle period, with the wake page (dev 371-374).
  5. Turning dev off and on keeps the files (dev 425) and renormalises ownership to the profile's mapping (C3.3).

### C6. Caps: capabilities and limits

- **Where.** Dev §1: the container gets six capabilities in its bounding set so a root exec can install, and "a
  process running as 10001 holds none of them" (dev 109-111), to be confirmed first (dev 445-447). The seal refuses
  any added capability today (`SealFlags.cs:98-100`). Limits: dev leaves them to the builder (spike: 4 GB, 2 CPUs,
  1024 pids, 2 h idle; dev 517-518); undo's timings assume the helper's one CPU (undo 28, UP2); egress caps a
  workspace at 64 connections (egress 85); dev caps concurrency per org and per person (dev 376-379).
- **Conflict (a defect found by DP0).** On the test host, a container created with `--user 10001:10001` and
  `--cap-add` of the six gives a 10001 exec **all six in its effective, permitted and ambient sets** (`CapEff:
  00000000000000db`, also with an explicit `-u 10001:10001`, and through the Docker-compatible API). Dev §1's claim
  is false as written; an agent would hold `DAC_OVERRIDE`, `SETUID` and `CHOWN`.
- **Decided (default; Jeff can override).**
  1. **The dev container is created with user `0:0`, and every agent exec names user `10001:10001`.** Probed:
     that exec has `CapEff`, `CapPrm` and `CapAmb` all zero (CLI and compat API); a root exec has the six; the
     container's main process runs as root and 10001 cannot signal it (`kill: Operation not permitted`). The service
     has one exec path that always sets the user, and a test that fails if an agent command runs with any capability.
     The dev seal checks user `0:0`, the effective set (default set minus `CapDrop`, as Podman reports it:
     `CapAdd=[]`, `CapDrop=[KILL NET_BIND_SERVICE SETFCAP SETPCAP SYS_CHROOT]`) and no-new-privileges.
  2. **`--userns=nomap` moves from the workplace tier into D1** for dev containers and their helpers: probed through
     the compat API, no extra storage, no measurable start cost, and the install exec's root becomes a sub-uid
     instead of the sandbox account.
  3. **Limits are admin tunables** on the admin Sandbox page, with the spike's figures as defaults; the helper keeps
     taking the workspace's limits (`HelperFlags.cs`), so a dev helper gets 2 CPUs.
  4. **Concurrency: one org cap in the home tier** (least-recently-used idle one stopped, else a queue that says its
     place). The per-person rule (dev 376-378) moves to the workplace tier.
  5. **cgroup delegation.** Deploy's installer adds the delegation drop-in "when the CPU controller is missing"
     (deploy 128-130); README step 5 asks for `cpu cpuset io memory pids` (README 571-575); dev calls delegation a
     later workplace host change (dev 380-383, 483-484). Probe: the test host already delegates `cpu memory pids`
     by systemd's default, with no drop-in, and rootless Podman can place containers under a named slice whose
     memory and CPU limits are set without root. So the home tier needs no delegation step; only **io** needs the
     drop-in, for the workplace slice (W3). README step 5 and `PodmanSandboxRunner.cs:31` should say so.

### C7. Who owns the host-prerequisite checks

- **Where.** Dev: "setup checks for it and says so" (dev 201); "what setup and the health check report about each
  host prerequisite" left to the builder (dev 523-524). Deploy: `install` host checks and root work (deploy
  123-130), `doctor`'s Sandbox group (deploy 150-151), Admin → System shows the same checks (deploy 154-155), the
  no-sandbox state (deploy 236-238). Egress: `MESHSTEAD_HOST_ADDRESSES` written by setup (egress 98, 148). Undo: the
  floor. Today: the service reports delegated cgroup controllers (`IEngineInfo.cs:15`, `:49`) and Admin → Sandbox
  shows a warning (README 575).
- **Decided (default; Jeff can override).** **The sandbox service measures what it can see and reports it in
  `/status`**: engine and runtime versions, delegated controllers, the storage filesystem's type, mount options
  (`prjquota`), free space and whether it is Postgres's filesystem, the seccomp profile file, the socket directory's
  modes, an available stronger runtime. Admin → Sandbox renders each as found / why it matters / the exact fix.
  The CLI's `doctor` reads the same status rather than re-implementing it, and adds only what the service cannot
  see (linger, sub-uid ranges, `MESHSTEAD_HOST_ADDRESSES`). The installer, or the README until it exists, does the
  root work. Checks warn; nothing blocks except what fails on its own (a missing seccomp file makes Podman refuse).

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
     sealed profile, which dev's anti-goal permits (it forbids weakening, dev 54). It must allow `clone` only without
     `CLONE_NEWUSER` and answer `clone3` with `ENOSYS`, or glibc stops making threads. Probed: node workers, npm, git,
     apt and dpkg still run. The profile is passed to Podman as a **file path** (the compat API refuses inline JSON:
     "file name too long"), and the seal checks `seccomp=<path>` in `SecurityOpt` (inspect shows it).
  2. **AppArmor is dropped** from step 11 and from dev §5: rootless cannot use it. Seccomp plus the runtime option
     carry that layer.
  3. **The runtime option is gVisor only**, from the distribution's `runsc`, when DP5 passes; krun is dropped until a
     supported distribution packages it.

### C9. How package layers are built

- **Where.** Dev §3: a background `FROM <dev image by digest>` build with `RUN apt-get install`, "through the egress
  proxy" (dev 165-167). Egress: any Podman network reaches the host and the LAN, which is why the container keeps no
  network at all (egress 55-58).
- **Conflict.** A `podman build` step gets a network by default, which would bypass the core's guard.
- **Decided (default; Jeff can override).** **A layer is built in a sealed helper**: the dev image by digest, no
  network, its own socket directory and forwarder, a root exec of `apt-get install` with the sorted set, then
  `podman commit` of that helper (never a container an agent has run in). Probed with an ordinary network for the
  timing only: a live install of `ffmpeg` in a fresh container took 38 s, the commit 2 s, and a no-network start from
  the committed image ran `ffmpeg` in 3.5 s. DP8 repeats it through the socket once E1 exists.

### C10. Smaller overlaps

- **Seal profiles.** Egress makes `Difference` take the expected profile (egress 111-113). Decided: one seal function
  over a profile record; the dev profile is the networked profile plus listed deltas (user `0:0`, the six
  capabilities, writable root, nomap, noexec `/tmp` and `/dev/shm`, the dev image, dev limits, the control socket).
- **Startup files.** Egress runs `bash --noprofile --norc` (egress 205-207), so tools that rely on `.bashrc`
  activation (mise, nvm, a venv) are not on PATH. Decided: the dev profile's `PATH` includes `/workspace/.local/bin`
  and the pinned toolchains' shim directories, listed in the seal.
- **Undo's dev card.** Undo asks the person "carry on without undo, or stop" in a dev workspace before the first
  change when no undo point can be made (undo 140-144). Decided: it ships with restic (D5), not before; with tar, a
  dev workspace past 0.9 GB would raise it on every reply. Until D5 a dev workspace gets the scratch behaviour: the
  reply runs and the card says why there is no undo.
- **Room panel and admin page** already exist in part (`SandboxPage.vue` is a status page; usage, stop and delete
  routes exist). The dev slices extend them; nothing new is a separate page.

## 2. Revised build order

**Prerequisites from other tracks.** **E1** (egress §5, egress 145-149): socket, forwarder, the core's relay, the
networked profile and seal, toggles, the startup-file rule. **Undo M1** (undo 194-198): loud, capped, floored tar.
No dev slice needs **E2** (the LAN list) or undo M3.

| Slice | What an agent (or person) can do that it cannot today | Contents | Needs |
|---|---|---|---|
| **D0** | Nothing new: today's sealed and E1's networked containers can no longer make user namespaces or call `keyctl` | The pinned profile (C8.1) for every workspace and helper container; seal checks its path; installed beside the Podman socket's user | none (can ship before E1 or inside it) |
| **D1 Dev room, installs by name** | `apt-get install -y ffmpeg` works and the package is there next time; the agent is never root | Admin "Turn on dev" (with C2.2's acknowledgement); dev profile (C10) with user `0:0` and agent execs as 10001 (C6.1), nomap (C6.2), image with no 10001-writable dir outside `/workspace`, `/tmp`, `/dev/shm` (probe found `/var/tmp`, `/run/lock`); dev image with pinned toolchains; `control.sock`; install tool and `apt`/`apt-get`/`sudo` shims; names validated; package list in service state; **replay from service state** when a new container starts, said in the first command's result; package-set id on checkpoint records (C3.1); helpers on the base image with the workspace's mapping (C3.2-3); storage-filesystem warning on Admin → Sandbox (C7); prompt dev block (C2.4) | E1, undo M1, D0 |
| **D2 Servers that stay up** | Start a named server or a templated Postgres/Redis that survives between turns, container replacement, a sandbox restart and an undo; read its log | Declared servers, templates, data under `/workspace/.services` (left out of undo), relaunch after restore (undo M4), idle-means-unused and maximum age, servers count as in flight (C2.3), org concurrency cap with queue, room panel Stop and server list | D1 |
| **D3 Previews** | People in the room open what the agent built, with hot reload | One host per preview (`*.localhost` and wildcard modes), ticket, `__Host-` cookie, interstitial, header hygiene, declared ports only, one port range, the `preview` card, the wake page, a persistent tunnel over `control.sock` (C1.5); a registrable domain other than the public address's (connections §13) | D2 |
| **D4 Package layers** | A new container has its packages in seconds and with no network, not after a replay | Sealed-helper build and commit (C9), keyed by base digest and set, shared, collected after a grace, drift report, loud failure when neither layer nor network is there; deletes D1's replay | D1, DP8 |
| **D5 Undo at dev scale** | Undo works on a 10 GB project; the person chooses when it cannot | Undo M2 (restic, take-ahead) and the carry-on-or-stop card (C10) | UP1-UP5; independent of D2-D4, schedule by need |
| **D6 Disk and the admin list** | An admin sees each workspace's size, undo bytes, last use and servers, with Stop, Reset and Delete; one workspace cannot quietly take the disk | Soft cap for every workspace, package-set cap, the shared floor (C4.1-2), the footprint line (C4.5), Reset as undo point plus wipe (C5.3), sort by last use (C5.2) | undo M1, D1 |

**Workplace tier, renumbered:** W1 read-only TLS proxy and write egress (their own design; Q1); W2 XFS project quotas
with the root helper (DP1), on the filesystem C4.3 already made; W3 the workspace slice and admission on the sum of
limits (DP7; only io needs a host change); W4 the gVisor option (DP5); W5 the audit log, and a wildcard domain
required for non-local installs. AppArmor is gone (C8.2); nomap moved to D1.

**The first slice worth building is D1**, planned as soon as E1's plan fixes the networked profile and socket it
reuses. **D0 is the first to ship**: a few lines of profile and seal, proved on the test host, with no dependency, and
it closes a gap in today's sealed containers; it can go now or inside E1. D2 then D3 deliver the design's first goal
(dev 35); D3 may not ship before D2's declared ports exist (dev 331-332).

## 3. Probe plan

**Safe, read-only or container-only (run in the login user's own rootless Podman; nothing of the deployment
touched).** Results below.

| Probe | Status | Result in one line |
|---|---|---|
| DP0 capabilities (dev 445-447) | **Run** | Fails as designed (10001 holds the six); passes with container user `0:0` and exec as 10001 (C6.1) |
| DP2 seccomp | **Run** | Default allows userns and `keyctl`; proposed profile refuses all listed, workloads run (C8.1) |
| DP3 nomap | **Run** | Accepted through the compat API; 0.16-0.19 s create+start; no extra storage; root lands on host uid 100000 |
| DP4 AppArmor | **Run** | Unavailable rootless; no host change needed to know it (C8.2) |
| DP6 transport, container part | **Run** | Read-only bind connect works as 10001; re-created socket seen; `EROFS`; only `lo`; `ENETUNREACH`; another host user refused |
| DP7 slice, memory and CPU part | **Run** | Named slice works rootless; memory and CPU weight set without root; `io.weight` absent (io not delegated) |
| DP1 rootless part | **Run** | Both size options refused on ext4 |
| DP8 layer commit, timing | **Run** (ordinary network) | install 38 s, commit 2 s, start from layer 3.5 s |
| DP3 follow-up: ownership normalisation time on 200,000 files | Can run now | `podman run --userns=nomap … chown -R 10001:10001 /workspace` on a filled throwaway volume; time it |
| DP6 egress items 2-5 with the real forwarder (egress 182-184) | At E1 build | container-only, same method as above |
| DP8 through the socket | At D4 build | container-only, after E1 |
| UP1-UP5 (restic) | Can run now | container-only in a throwaway volume, as undo 168-176 says; not run here (out of scope) |

**Host change, needs Jeff's go.** Each is reversible; none touches the running stack unless stated.

| # | For | Commands | Risk | Rollback |
|---|---|---|---|---|
| H1 | DP1 (XFS project quotas, and the C4.3 filesystem shape) | `sudo apt-get install -y xfsprogs`; `sudo fallocate -l 8G /var/tmp/dws-probe-xfs.img`; `sudo mkfs.xfs -q /var/tmp/dws-probe-xfs.img`; `sudo mkdir /mnt/dws-probe-xfs`; `sudo mount -o loop,prjquota /var/tmp/dws-probe-xfs.img /mnt/dws-probe-xfs`; `sudo install -d -o jeff -g jeff /mnt/dws-probe-xfs/s`; then as the login user with a throwaway store, `R="--root /mnt/dws-probe-xfs/s/root --runroot /run/user/1000/dws-probe"`: `podman save localhost/meshstead-sandbox-runtime:test \| podman $R load`; `podman $R volume create --opt o=size=100m q1` (does rootless set a quota itself?); `podman $R run --rm --storage-opt size=200M <img> df -h /` (rootless root-filesystem size); `podman $R volume create q2`; `d=$(podman $R volume inspect q2 --format '{{.Mountpoint}}')`; `sudo xfs_quota -x -c "project -s -p $d 4242" -c "limit -p bhard=100m ihard=10000 4242" /mnt/dws-probe-xfs`; `podman $R run --rm -v q2:/w <img> sh -c 'df -h /w; dd if=/dev/zero of=/w/f bs=1M count=200; echo rc=$?'`; an inode flood with `touch` in a loop | Low: an 8 GB file on the root filesystem (76 % used), the xfs module loads, one loop device. The deployment is not touched | `podman $R system reset -f`; `sudo umount /mnt/dws-probe-xfs`; `sudo rm /var/tmp/dws-probe-xfs.img`; `sudo rmdir /mnt/dws-probe-xfs`; `sudo apt-get remove -y xfsprogs` |
| H2 | DP7 io (W3 only) | `sudo mkdir -p /etc/systemd/system/user@.service.d`; `printf '[Service]\nDelegate=cpu cpuset io memory pids\n' \| sudo tee /etc/systemd/system/user@.service.d/delegate.conf`; `sudo systemctl daemon-reload`; it applies when a user manager restarts, so prove on the login user: `sudo systemctl restart user@1000.service`; `cat /sys/fs/cgroup/user.slice/user-1000.slice/user@1000.service/cgroup.controllers`; `podman run -d --name p --cgroup-parent=dws-probe.slice <img> tail -f /dev/null`; `systemctl --user set-property --runtime dws-probe.slice IOWeight=20`; read `io.weight` | Medium: restarting `user@1000` ends that user's user services. Taking effect for the sandbox user needs `user@1002` restarted, which restarts its Podman socket and so the running sandbox: **not** part of the probe | `sudo rm /etc/systemd/system/user@.service.d/delegate.conf`; `sudo rmdir` the directory; `sudo systemctl daemon-reload`; `sudo systemctl restart user@1000.service` |
| H3 | DP5 (gVisor, W4 only) | `sudo apt-get install -y runsc`; `podman --runtime /usr/bin/runsc run --rm --network none <img> true`; then the seal suite and a timed `npm install` and build under it | Low: one package from the distribution, used only when asked for. The packaged version is from 2024-07; rootless support under it is the open question | `sudo apt-get remove -y runsc` |
| H4 | Egress verify 1 (egress 180-181): the service, in Docker as `MESHSTEAD_SANDBOX_UID`, re-creates a socket the Podman container sees | `docker run --rm --user 1002:1002 -v <throwaway dir>:/e <small image> python3 -c '<bind /e/x.sock>'` beside a Podman container mounting that directory | Low, but it runs a container on the Docker daemon the stack uses; listed here because the brief says not to touch the deployment's engine | `docker rm -f` the container; remove the directory |
| H5 | Egress verify 6 and 7 (egress 185-187): the core container's interfaces and answers; 1 GB and 500 connections through the relay | `docker exec <core> …` (read-only) and a load test against a throwaway stack | Reads inside the running core; the load test needs a throwaway stack | none for reads; stop the throwaway stack |
| H6 | The real dedicated filesystem (C4.3), when the owner wants it | Stop the sandbox; make an XFS loop file with `prjquota` (size the owner picks; 217 GB is free today); move the sandbox user's Podman storage onto it; fstab entry; start the sandbox | Medium: a deployment change with downtime for workspaces | Stop the sandbox, move the storage back, remove the fstab line and the file |

Not needed: loading an AppArmor profile as root (DP4 is answered without it).

## 4. Probe results

All commands ran over `ssh jeff@10.0.0.11` (as `.superpowers/remote-test.sh` reaches the host), as the login user,
in that user's rootless Podman with the image `localhost/meshstead-sandbox-runtime:test` already in its store.
Throwaway names began `probe-dws-`; every container, volume, image, socket, slice drop-in and the probe directory were
removed afterwards (checked: zero left). No host configuration was changed; nothing ran as the sandbox user.
`sudo -n` was used twice, only to run a read as the unprivileged `nobody` user. Output below is verbatim except where
cut with "…".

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

The sandbox storage shares the root ext4 filesystem with everything else; `xfsprogs` is not installed; io and
cpuset are not delegated; no libkrun package exists.

### DP0: capabilities of a root exec and a 10001 exec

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
$ podman exec -u 10001:10001 probe-dws-caps5 grep -E '^(CapPrm|CapEff|CapAmb)' /proc/self/status   # explicit user, same create
CapPrm: 00000000000000db   CapEff: 00000000000000db   CapAmb: 00000000000000db
$ podman exec probe-dws-caps /usr/local/bin/suidcat /proc/self/status | grep -E '^(Uid|CapEff|CapPrm)'  # setuid-root copy of cat
Uid: 10001 10001 10001 10001   CapPrm: 00000000000000db   CapEff: 00000000000000db
$ podman exec probe-dws-caps sh -c 'find / -xdev -writable 2>/dev/null | grep -v -E "^/(proc|sys|workspace|tmp|dev/shm)(/|$)"'
/run/lock
/var/lock
/var/tmp
```

Variant that works (container user `0:0`, exec names 10001):

```
$ podman run -d --name probe-dws-caps2 --user 0:0 --network none --cap-drop ALL \
    --cap-add CHOWN,DAC_OVERRIDE,FOWNER,FSETID,SETUID,SETGID --security-opt no-new-privileges --init $IMG tail -f /dev/null
$ podman exec -u 10001:10001 probe-dws-caps2 grep -E '^(Uid|CapPrm|CapEff|CapBnd|CapAmb)' /proc/self/status
Uid: 10001 10001 10001 10001   CapPrm: 0000000000000000   CapEff: 0000000000000000
CapBnd: 00000000000000db   CapAmb: 0000000000000000
compat API, same container, POST /containers/…/exec {"User":"10001:10001"}:  CapEff: 0000000000000000  CapAmb: 0000000000000000
compat API, {"User":"0:0"}:                                                CapEff: 00000000000000db  CapAmb: 0000000000000000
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
`0:0` variant needs no wrapper. Control (sealed flags, no `--cap-add`): root and 10001 execs both `CapEff:
0000000000000000`.

### DP2: seccomp

`sysprobe.py` calls each syscall with harmless arguments and prints the errno; `cloneprobe.py` tries
`clone(CLONE_NEWUSER|SIGCHLD)` first in a fresh process, then a fork, a thread and a subprocess. `mkprofile.py` builds
the proposed profile from Podman's default: it removes the listed names from every allow rule, denies them with
`EPERM`, allows `clone` only when `flags & 0x10000000 == 0`, and answers `clone3` with `ENOSYS`. Denied names:
`unshare setns io_uring_setup io_uring_enter io_uring_register bpf userfaultfd keyctl add_key request_key
perf_event_open mount umount umount2 fsopen fsconfig fsmount fspick open_tree move_mount mount_setattr pivot_root`.
Flags for every run: `--rm --network none --read-only --cap-drop ALL --security-opt no-new-privileges --user
10001:10001`.

```
== container as 10001, Podman default profile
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
== proposed profile, full list
unshare(CLONE_NEWUSER)     refused EPERM
io_uring_setup             refused EPERM
bpf(MAP_CREATE)            refused EPERM
userfaultfd                refused EPERM
keyctl(GET_KEYRING_ID)     refused EPERM
perf_event_open            refused EPERM
mount(tmpfs)               refused EPERM
fsopen(tmpfs)              refused EPERM
clone(CLONE_NEWUSER)       refused ENOSYS
thread create              works
== proposed profile, fresh process
clone(CLONE_NEWUSER) refused ENOSYS
fork works
thread works
subprocess: 0
== proposed profile: node worker + npm + git + bash pipeline
node worker ok
11.19.1
git init ok
3
== root exec with the six capabilities, proposed profile: same refusals; apt and dpkg start
apt 3.0.4 (amd64)
Debian 'dpkg' package management program version 1.22.22 (amd64).
== default profile names (python read of /usr/share/containers/seccomp.json)
defaultAction SCMP_ACT_ERRNO defaultErrnoRet 38
unshare [ALLOW]  clone [ALLOW]  clone3 [ALLOW]  io_uring_setup []  keyctl [ALLOW]  mount [ALLOW]  fsopen [ALLOW]
userfaultfd [ERRNO]  bpf [ALLOW only with CAP_SYS_ADMIN or CAP_BPF]  perf_event_open [ALLOW only with CAP_PERFMON]
```

Through the Docker-compatible API (`podman system service`, `POST /v1.41/containers/create`):

```
SecurityOpt ["no-new-privileges", "seccomp=/home/jeff/probe-dws/dev-seccomp.json"]  → create 201, start 204
  in the container: unshare NEWUSER: refused errno 1
  inspect: SecurityOpt=[no-new-privileges seccomp=/home/jeff/probe-dws/dev-seccomp.json]
SecurityOpt ["seccomp=<the profile's JSON text>"]  →
  {"cause":"file name too long","message":"container create: opening seccomp profile failed: open {\n \"defaultAction\": …
```

An earlier run of `sysprobe.py` showed `clone(CLONE_NEWUSER)` refused under the default profile only because the
preceding `unshare` had already moved the process into a new namespace; `cloneprobe.py` in a fresh process is the
reliable reading (allowed under the default).

### DP3: `--userns=nomap`

```
overlay MiB before: 1076
nomap container 1 create+start: 0.19 s; overlay MiB now: 1076
nomap container 2 create+start: 0.16 s; overlay MiB now: 1076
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

### DP4: AppArmor

```
$ podman run --rm --network none $IMG cat /proc/self/attr/apparmor/current
runc (unconfined)
$ podman run --rm --network none --security-opt apparmor=containers-default-0.66.0 $IMG cat /proc/self/attr/apparmor/current
Error: apparmor profile "containers-default-0.66.0" specified, but Apparmor is not enabled on this system
```

### DP6: the socket transport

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

So the socket path inside the container is short; the host path can exceed the 108-byte limit, which matters only
for whatever binds or connects by path on the host side. The service must bind under a short path of its own (or
by a directory descriptor); Podman only needs the directory as a bind source.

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
layer image size: 842322070 bytes, layers: 7
$ podman run --rm --userns=nomap --network none --user 10001:10001 localhost/probe-dws-layer:ffmpeg sh -c 'ffmpeg -hide_banner -version | head -1'
ffmpeg version 7.1.5-0+deb13u1 Copyright (c) 2000-2026 the FFmpeg developers
start from the layer image with no network, run ffmpeg: 3493 ms
overlay MiB with layer: 1523
overlay MiB after cleanup: 1076
```

## 5. Open questions for Jeff

Only one departs from a stated principle; everything else above is decided.

- **Q1. Is the read-only TLS proxy still required for workplace installs?** Dev owner decision 3 makes it required
  (dev 485-487) and goal 5 promises that private data does not leave by default (dev 40-41). The later egress
  rulings ("we can't hamstring the sandbox", egress 5-6) and its "no Limited level" reasoning (egress 216-217) point
  the other way, and egress's shared-room floor already covers other people's words. No home slice needs the answer;
  W1 waits on it. Default until answered: the dev decision stands for the workplace tier.

Host changes are not questions: H1-H6 above are listed for a go.

## 6. What to delete or simplify

- **Dev build step 7**, the package-host allowlist, the port 80/443 rule and the TLS server-name check (C2.1).
- **The forwarder that 10001 cannot signal** (C1.1), and **the fallback network transport** with its per-workspace
  proxy and network clean-up (C1.4).
- **The 7-day deletion grace** and the **"flagged for cleanup" state** (C5.1-2).
- **AppArmor** from dev §5, step 11 and the probe list (C8.2); **krun** from the runtime option (C8.3).
- **A separate seccomp profile for dev**: one profile for every container (C8.1).
- **A second host step for quotas**: the dedicated filesystem is XFS with `prjquota` from the start (C4.3).
- **A home-tier cgroup delegation step**: the default already delegates what the home tier uses (C6.5).
- **The per-person concurrency rule** in the home tier (C6.4).
- **A second free-space rule**: one floor for undo and commands (C4.1).
- **Reseal by container recreation** when network goes off, if E1 adopts socket presence (C1.3).
- **D1's replay**, as soon as D4's layers land; it exists only so D1 is usable on its own.
- **Two lists numbered P1…**: prefixed DP and UP.
- Not deletable: the loud "missing packages" result (still needed when neither layer nor network is there), the
  maximum age (a preview polled by an open tab would otherwise keep a workspace awake), and the shared-room
  acknowledgement (a floor for other people's words).

## Edits the source specs need once this is accepted

Listed, not made here: dev 109-111 (the `0:0` container, C6.1), 165-167 (C9), 172 (C3.1), 228-236 (C8), 256-259
and 462 (C2.1), 278-290 (C1), 376-383 (C6.4-5), 409-416 (C5), 437-447 (DP numbering and results), 451-475 (this
build order), 483-487 and 496-510 (owner and settled points touched by C2, C5, C6); egress 38-44 and 86-87 (C1.2-3)
and 133-139 (C2.4); undo 121-122 (C3.2-3) and 140-144 (C10); deploy 128-130 (C6.5); README 571-575 (C6.5);
`PodmanSandboxRunner.cs:31` wording (C6.5).
