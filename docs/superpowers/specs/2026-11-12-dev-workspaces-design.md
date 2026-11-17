# Meshstead: dev workspaces (design)

Date: 2026-11-12. Builds on the sealed sandbox (`src/Meshstead.Sandbox`, README "The sandbox") and on what a
throwaway spike learned (branch `spike/dev-workspace`, never merged; notes in
`.superpowers/sdd/dev-spike/findings.md`). Decisions marked *owner* were made by the project owner on the
independent design read. Everything else is the design's own call and can be challenged in planning.

Nothing in this document has been built. Items the design depends on but that were not tested are collected
in "Prove first" and are marked *(prove first: Pn)* where they are used.

## Why

An agent in Meshstead today has a sealed scratch workspace: enough to run a script, not enough to build and
run a small web app that a person opens in their browser. The spike showed that this is reachable (an agent
built an app, served it, and the owner opened it) and what it costs if done the short way.

Two things the owner cares about shape every choice here:

- **Fewer "my shell doesn't have X and I can't add it."** An agent that needs `ffmpeg` should be able to get
  it by doing what agents already do (`apt-get install -y ffmpeg`), without a person stepping in.
- **Speed matters.** The owner declined a storage change in the spike because it cost speed. Where this
  design trades speed for safety it says so, and it prefers options that are faster than the spike.

The spike got the first by making the agent root inside its container. That one choice produced most of the
concerns it raised. This design gets the same result while keeping the agent unprivileged, and moves the
privileged parts (installs, egress, servers, previews) into the sandbox service, where they can be checked.

Meshstead is a public, self-hosted tool. The same design has to be safe on one box at home and in a
workplace of about 300 people, so it is built in two tiers.

## Goals, non-goals, anti-goals

**Goals**

1. An agent can build, run and iterate on a small web app, and people in the room can open it.
2. An agent can add system packages by name, user-space tools freely, and rarely gets stuck on a missing tool.
3. A workspace that is compromised (by a hostile package or a prompt-injected agent) cannot reach other
   workspaces, the sandbox account, the core, Postgres, or the host's network.
4. One workspace cannot exhaust disk, memory or CPU for the rest of the install.
5. Workplace tier: private data an agent knows does not leave through the workspace's network by default.
   The home tier's gate does not promise this (component 6).
6. Command latency stays where the spike measured it (about 0.5 s per command in a warm container), and a
   returning workspace never waits on a package replay.

**Non-goals**

- A general hosting platform. Previews are for room members, not public deployment.
- Arbitrary root for the agent: editing `/etc`, installing a local `.deb`, loading kernel modules.
- Docker-in-workspace, nested containers, or privileged devices.
- A perfect data barrier. Low-bandwidth leaks through third-party request logs remain and are documented.

**Anti-goals** (things this design must not turn into)

- Weakening the sealed scratch profile to make dev workspaces easier.
- A design that needs root on the host to install the home tier beyond one storage mount.
- Agent-writable state that a privileged step later trusts.
- Credentials inside a workspace.

## The sealed scratch profile is unchanged

The existing profile stays exactly as it is: user 10001, read-only root filesystem, every capability
dropped, no network, no-new-privileges, 1 GB / 1 CPU / 256 pids, 5-minute idle reap, one volume at
`/workspace`, an environment of exactly four variables. `SealFlags.Matches` keeps checking it.

A dev workspace is a second profile with its own exact seal, on the room's existing volume (a profile
switch, not a new workspace). Only an admin sets a room to dev, and can turn it back off. Anything a dev
workspace adds (a second mount, a writable root filesystem, extra environment variables) is listed in the dev
seal and checked the same way; a container that differs is replaced, once, when the seal changes on upgrade.

## What the spike taught

Carry these forward; they are the reason for several choices below.

- **Root is the sandbox account.** Rootless Podman maps container root to the sandbox service's own host
  user. That user owns the Podman socket, the image store and every workspace's volume. An escape as root
  takes all of it; an escape as 10001 lands on a sub-uid that owns nothing.
- **The packages.txt injection hole.** The spike recorded installed packages in
  `/workspace/.meshstead/packages.txt` and replayed them as root with `xargs apt-get install`. That file is
  agent-writable. A line such as an apt option or a path to a local `.deb` becomes root code execution in
  the next container. It was harmless only because the agent was already root.
- **The Podman capability-reporting bug.** Podman's inspect reports capabilities relative to its default
  set, not as the literal add and drop lists the container was created with. The seal check compared
  literally, found a difference on every command, and replaced the container each time. Any seal check on
  capabilities must compare the effective set.
- **Replay is slow and silent.** Reinstalling `ffmpeg` took about 65 s on every new container, picked up
  whatever version Debian had that day, and on failure only wrote a log file while the container was used
  without the packages.
- **"Has a background process" is not "is serving".** The spike kept any dev container alive while anything
  ran in it. A stray `sleep infinity` pins 4 GB indefinitely.
- **A shared preview host is not a boundary.** Path-scoped cookies do not stop one preview's script from
  fetching another preview on the same origin with the viewer's cookie.
- **An allowlist is not a data barrier.** `CONNECT github.com:443` is an opaque tunnel: push, gists.
- Smaller findings: per-workspace networks were never deleted; one proxy was attached to every workspace's
  network; the preview tunnel spawned a process per connection and could not upgrade to WebSocket; the two
  preview port checks disagreed (3000–9000 in the core, 1024 and up in the sandbox); checkpoints archived
  `node_modules`; the dev image fetched an installer with `curl | sh` and referenced base images by tag.

## Components

Each component says what is built, why, what it costs, and what proves it.

### 1. The agent is never root (*owner*)

**What.** Every agent command in a dev workspace runs as 10001 with no capabilities and no-new-privileges,
as in the sealed profile. The root filesystem is writable, but only by the install step (component 2).
No directory outside `/workspace`, `/tmp` and `/dev/shm` is writable by 10001; the image is built so that
this holds (`/var/tmp`, lock and run directories included).

The container is created with the six capabilities apt needs (CHOWN, DAC_OVERRIDE, FOWNER, FSETID, SETUID,
SETGID) in its bounding set, so a root exec can use them. A process running as 10001 holds none of them and,
with no-new-privileges, cannot gain them.

`/workspace` stays exec (toolchains need it); `/tmp` and `/dev/shm` are noexec, nosuid, nodev. `HOME` is
`/workspace` and user-space tools install under it. On start, ownership in the volume is normalised to 10001.

**Why.** It removes the escape-to-sandbox-account path for agent code, removes root-owned files from
`/workspace`, and makes the root filesystem trustworthy enough to build images from.

**Cost.** Arbitrary root actions stop working. This is the line the owner chose.

**Tests.**
- As 10001, `find / -xdev -writable` lists only paths under `/workspace`, `/tmp` and `/dev/shm`.
- A script in `/tmp` or `/dev/shm` cannot be executed; one in `/workspace` can.
- A 10001 process has an empty effective, permitted and ambient capability set; a setuid binary does not
  raise it.
- The dev seal check passes on a correct container across two consecutive commands (the spike's bug) and
  fails on one with an extra capability, a third mount, or a different user.

### 2. Installs by package name, through the service (*owner*)

**What.** The sandbox service exposes one operation: install these Debian packages in this workspace.

- The agent reaches it two ways: a Meshstead tool, and shims for `apt-get`, `apt` and `sudo` on PATH that
  forward `install <names>` to the service, so the habitual command works. Anything else the shims are
  asked to do is refused with a message that says what is allowed.
- The service validates each name against Debian's package-name grammar (lowercase letters, digits, `+`,
  `-`, `.`; optional `=version`). No options, no paths, no URLs. It rejects the whole request otherwise.
- The service then runs `apt-get install` as a root exec in the container, with a fixed argument list and a
  sealed environment, through the egress proxy.
- The list of installed packages lives in the service's own state, keyed by workspace. Nothing under
  `/workspace` is read by a privileged step.
- A package set has a size cap (component 4).

The shim reaches the service over the workspace's transport (component 6): the socket, or the fallback
network if P6 fails.

**Why.** The agent chooses the package; Debian's signed archive supplies the content. Root code is the
package's maintainer scripts, not the agent's.

**Cost.** One round trip per install (tens of milliseconds, against installs that take seconds). A shim to
maintain. Agents that try other root actions get a clear refusal.

**Tests.**
- Hostile names are rejected: `-o APT::Update::Pre-Invoke::=…`, `./x.deb`, `../x`, `a b`, a URL, a name
  with a newline.
- `apt-get install -y ffmpeg` typed by an agent installs it; `apt-get remove`, `sudo bash` are refused.
- Writing any file under `/workspace/.meshstead/` changes nothing about what is installed next time.
- While an install runs, a 10001 process cannot alter the files it writes or signal it.

### 3. Package layers instead of replay

**What.**

- **Live install** (component 2) puts the package in the running container at once.
- **Background build.** The service builds an image `FROM <dev image by digest>` with one `RUN apt-get
  install` of the workspace's sorted package set, through the egress proxy. The image is keyed by a hash of
  the base digest and the package set.
- **Next start.** A new container for that workspace starts from the keyed image. No replay, no network.
- **Sharing.** Two workspaces with the same set use the same image.
- **Drift.** Versions change only when the dev image is rebuilt, which rebuilds the layers. Name and
  installed version are recorded for the workspace's report.
- **Checkpoints.** The package set id is recorded with each checkpoint and restored with it.
- **Loud failure.** If a container must start and neither the keyed image nor the mirror is available, the
  first command's result names the missing packages. It is never only a log line.
- **Garbage collection.** Layers no workspace refers to are removed after a grace period.

The dev image itself references base images by digest and installs pinned releases; no `curl | sh`.

**Why.** It fixes drift, offline starts and the 65 s wait together, and never trusts agent-modified state:
the layer is built from names, not committed from a container an agent has run in.

**Cost.** About a minute of background build per new package set, a build cache to collect, and storage for
layers (shared, and on the dedicated filesystem). It is faster than the spike for every start after the
first.

**Tests.**
- Install a package, remove the container, block the mirror: the next container has the package and starts
  in normal time.
- Two workspaces with the same set resolve to one image.
- A dev image bump rebuilds the layer; the recorded versions change in the report.
- With image and mirror both unavailable, the command result names the missing packages.

### 4. Disk

With an unprivileged agent, the agent-writable disk is `/workspace`, plus what an install adds.

**Home tier (*owner*: now).**

- The sandbox account's Podman storage (images, layers, volumes) sits on its own filesystem: a partition, a
  logical volume, or a loop-mounted file. A full sandbox disk cannot stop Postgres or the core. This is the
  one root step the home tier asks for; setup checks for it and says so when it is missing.
- A soft cap per workspace: the service measures the volume after commands and, over the limit, refuses
  further commands except ones that free space, and says why. This is not a hard quota; the filesystem
  bounds the damage.
- A cap on the size of a package set, checked before the layer is kept.
- `/dev/shm` and `/tmp` are size-limited and counted against the memory limit.

**Workplace tier (*owner*: later).**

- XFS project quotas on that filesystem, one project per workspace volume, set by a small root helper (a
  systemd unit with a narrow interface) that the service calls when it creates a volume. Hard block and
  inode limits. `df` inside the workspace then reports the quota, not the host's disk.
  *(prove first: P1)*

**Cost.** Home: one mount, and a measurement after commands (keep it cheap; a filesystem-level usage figure
where available, otherwise a bounded walk). Workplace: a root-owned helper the owner must approve; quota
overhead on XFS is negligible.

**Tests.**
- Fill one workspace until writes fail: Postgres and a second workspace keep writing.
- Over the soft cap, a command is refused with the reason and `rm` still works.
- Workplace: `dd` hits ENOSPC at the quota; `df` shows the quota; an inode flood stops at the inode limit.

### 5. Kernel surface and isolation options

**What.**

- A seccomp profile shipped with Meshstead and pinned, not inherited from the engine. It denies creating
  user namespaces, `io_uring`, `bpf`, `userfaultfd`, `keyctl`, `perf_event_open`, and the mount family.
  *(prove first: P2)*
- Workplace tier: `--userns=nomap` (or an equivalent explicit mapping) so that even the install exec's root
  maps to a sub-uid, not the sandbox account. *(prove first: P3)*
- Workplace tier, host change: an AppArmor profile for workspace containers. *(prove first: P4)*
- A stronger runtime, gVisor or krun, selectable per org and **off by default** (*owner*). Expect
  file-heavy work (package installs, builds) to be several times slower under gVisor; the setting says so.
  *(prove first: P5)*

**Why.** Agent code runs as an unprivileged user, so the remaining risk is a kernel bug reachable without
privilege. Most recent ones needed a user namespace or `io_uring`. The profile closes those cheaply. The
runtime option is for orgs that will pay speed for a second wall.

**Cost.** The profile costs nothing measurable; some tools that sandbox themselves with user namespaces
(a browser's own sandbox, for instance) need a flag to run without it, which the dev image's documentation
covers. nomap costs a one-time copy of the image per mapping.

**Tests.**
- `unshare -U true` fails; small probes for `io_uring_setup`, `bpf`, `userfaultfd` fail with EPERM.
- With nomap, a file created by the install exec is owned on the host by a sub-uid, not the sandbox account.
- With the runtime option on, the standard workspace test suite passes; the timing difference is recorded.

### 6. Egress

The data at risk is what the agent knows, not only what is in the workspace: a prompt-injected agent can
put anything from its context into a request. So the default has to hold for every dev workspace.

**Home tier (*owner*).** Today's gate: an allowlist of package hosts, public addresses only, ports 80 and
443, with the TLS server name checked against the tunnel's host. It is **not a data barrier** (it still
allows `git push`), and the room's settings copy and the README say so in those words. An admin can turn a
room's network off with a per-room toggle; installs then fail with a clear reason.

**The read-only proxy (*owner*: required for workplace; home adopts it when built).**

- A TLS-terminating proxy with a certificate authority generated per install. Its certificate is in the
  dev image's trust store at container creation and named in the environment variables the toolchains read
  (the dev seal lists them).
- Policy is host + method + path. Registries: GET and HEAD only. Git over HTTPS: fetch only, no push. No
  request bodies on anything, bounded header size, query strings dropped where the registry does not need
  them.
- It caches immutable artifacts, which makes repeat installs faster than today.
- One log line per request with the workspace, host, method and verdict; never a path or a body.
- The CA's private key lives with the proxy and nowhere else. It is never valid outside workspaces.

**Write egress (*owner*; workplace tier, its own later design).** `git_push` and `publish` tools on the
existing approvals and standing-approvals machinery. Per-person credentials are held by the core, encrypted
with the Data Protection key ring like provider keys; the workspace never sees them. A per-room grant can
allow named extra read-only hosts.

**Transport (home tier; the foundation of build step 1, gated by P6).** No network at all:

- The container keeps `--network none`.
- A second mount holds a per-workspace Unix socket directory owned by the service.
- A small forwarder in the container, started by the service under a uid that 10001 cannot signal, exposes
  `127.0.0.1:3128` and relays to the socket.
- The same socket directory carries the install shim's requests and the preview tunnel (component 7).

This removes cross-workspace layer-2 reachability, the one proxy attached to every network, leaked
networks, and network setup time at container start. It gives each workspace an identity for policy and
accounting without trusting an address. *(prove first: P6)* If P6 fails, the home-tier transport is the
spike's shape: one internal network and one proxy per workspace, deleted with the workspace. The shim and
the preview tunnel then use that network, and the dev seal lists it in place of the second mount.

**Residual.** A request path or a package name can carry a few bytes to a third party's logs. The
documentation says so plainly.

**Cost.** A real proxy component (not the standard-library script from the spike), CA handling for each
toolchain, the occasional tool that pins certificates, and a forwarder to maintain. TLS termination is
small against install times, and the cache pays it back.

**Tests.**
- With the room's network toggle off, nothing leaves and an install says why.
- Read-only proxy: `git push`, `npm publish`, a POST to a gist API, and a PUT to a registry fail; `git clone`,
  `npm install`, `uv pip install`, `dotnet restore`, `apt-get update` succeed.
- A tunnel to an allowed host with a different TLS server name fails.
- A name that resolves to a private address is refused; an address literal is refused.
- Workspace A cannot reach workspace B or the proxy's other clients by any address.
- Warm-cache install time is no worse than the spike's.

### 7. Previews

**What (*owner*).**

- **One host per preview.** Each workspace-and-port pair gets a random label under a wildcard preview
  domain that is a different site from Meshstead's own. Non-local installs need the wildcard DNS record and
  a wildcard certificate. Simple installs use `<label>.localhost` over an ssh tunnel, which browsers resolve
  to loopback and treat as a secure context; acceptable for local installs, given per-host origins and
  `__Host-` cookies.
- **Hosting.** The core serves preview hosts by Host header on its existing port. The wildcard route and
  certificate live in the operator's reverse proxy; a Traefik example is documented, not a dependency.
- **Handoff.** Meshstead's host checks session, room membership, dev room and port, then redirects with a
  ticket: single use, two minutes, bound to person, room and port. The preview host exchanges it for a
  `__Host-` cookie, HttpOnly, and re-checks membership on every request. Responses carry
  `Referrer-Policy: no-referrer`.
- **Tunnel.** A persistent connection over the per-workspace socket (component 6), not a process per
  connection. It streams, and it carries WebSocket upgrades so hot reload works.
- **At the root.** Apps serve at `/`, so they need no base-path awareness.
- **Header hygiene.** Meshstead's cookies never go to the app; the app cannot set cookies for a parent
  domain; forwarding headers from the browser are dropped.
- **First open.** A short interstitial says this is a workspace preview written by an agent, with the
  room's name, before the first visit to each preview host.
- **One port range**, checked in one place and passed down.
- **Declared ports only.** A preview reaches only the port of a declared server that asked to be previewed.
  Any other listening port (a database on 5432, a debugger) is never exposed, in range or not.
- **Preview card.** When a declared server's port answers, the service (not the model) posts a typed turn
  part, kind `preview` v1 (rich output), rendered as a card: app name, Open (new tab) and Stop. The part
  carries the server's id and no URL; the link is computed per viewer at render time. The agent is told not
  to write preview URLs (as with `share_file`). Running previews are also listed in the room's servers panel.

**Why.** A separate origin per preview is the only thing that stops one preview reading another or keeping
a service worker over it, and it removes the spike's base-path and WebSocket limits. The interstitial is
there because a preview is agent-authored content shown to other people and can imitate a sign-in page.

**Cost.** The owner of a non-local install must provide wildcard DNS and a certificate (DNS-01). A
host-to-workspace lookup on each request, cached.

**Tests** (in a real browser):
- Script in preview A cannot read a response from preview B, its storage, or its cookies.
- Script in a preview cannot call Meshstead's API as the viewer.
- A ticket works once; a replay is refused.
- With Postgres on 5432 and an undeclared listener on a port in range, a preview request to either is 404.
- A server coming up posts one card; Open reaches the app on its preview host; the stored part has no URL.
- A person removed from the room loses access on their next request.
- Hot reload over WebSocket works; a server-sent event stream arrives incrementally.

### 8. Servers, lifetime and capacity

**What.**

- **Declared servers.** A tool starts a named server with a command and a port. The service runs it,
  captures its log, reports its state, and starts it again after the container is replaced, the sandbox
  restarts, or a checkpoint is restored. Detaching with `setsid nohup` is no longer how servers stay up,
  and a stray process no longer keeps a container alive.
- **Service data lives in `/workspace`.** Everything outside `/workspace` is rebuilt with the container
  (component 3), so a database installed by apt and left in `/var/lib` would silently lose its data. A
  declared service keeps its state under `/workspace/.services/<name>` (for example
  `PGDATA=/workspace/.services/postgres`), and runs as 10001.
- **Service templates.** The dev image's common services (Postgres, Redis; SQLite is already a file) ship as
  templates the agent starts by name, with the data directory, socket and port placed correctly. A service
  is not previewable unless it is a web server declared as such.
- **The agent is told**, in the platform prompt's dev block: anything outside `/workspace` is rebuilt; keep
  data there.
- **Idle means unused.** A dev workspace is idle when no command has run and no preview request has arrived
  for the idle period. Idle workspaces are stopped. A preview request to a stopped workspace shows "asleep"
  with a wake button for room members, which starts the container and its declared servers.
- **Maximum age** for a running workspace, after which it is stopped the same way.
- **A list** in the UI of running dev workspaces and their servers, with Stop, for the room and for admins.
- **Concurrency.** Caps per org and per person. A workspace counts once: against the org total, and against
  the person who started its running servers or turn (per person: workspaces whose turns that person
  started in the last hour). At the cap, the least-recently-used idle one is stopped; if none is idle, the
  request waits in a queue and says so.
- **Workplace tier (*owner*: later).** All workspace containers run under one cgroup v2 slice with a
  memory maximum and a low CPU weight, so the core and Postgres keep headroom whatever workspaces do.
  Admission is decided on the sum of limits against that slice. This needs the cpu and io controllers
  delegated to the sandbox user, a host change. *(prove first: P7)*
- **Checkpoints** keep dependency directories and an undo puts them back (revised 2026-11-16 by the workspace
  undo design: a deduplicating store makes an unchanged one free, and undo must remove a planted package).
  Declared services' data in `/workspace/.services` is not checkpoint state and is not restored. Declared
  servers are not checkpoint state; the current list relaunches after a restore.

**Why.** The spike's dev containers could stay up forever and die silently on restart. Scale-to-zero with
a visible wake is cheaper and more honest than either.

**Cost.** A supervisor inside the service, a small amount of persisted state per server, and a wake delay
of a few seconds for a stopped workspace (no replay, because of component 3).

**Tests.**
- A declared server survives a sandbox restart and a checkpoint restore, with its log intact.
- Start Postgres from its template, write a row, rebuild the container (new package layer): the row is there.
- A workspace running only `sleep infinity` is stopped at the idle period.
- A preview hit on a stopped workspace shows the wake page; waking serves the app.
- At the cap, the next start queues and reports its place; it does not fail.
- Workplace: a memory hog in every workspace at once leaves Postgres latency flat.

### 9. Workspace lifecycle and teardown

**What.** A dev workspace belongs to its room, not to a chat: deleting a chat does not touch it.

- **Room panel.** *Stop*: servers and container; files kept. *Reset workspace*: wipes the files after a
  checkpoint or backup; confirmed by typing the room's name. *Turn off dev*: back to scratch; files kept.
- **Deleting a room** schedules its workspace for deletion after a 7-day grace. Until then an admin can
  restore it, and the nightly backup still covers the volume. Its servers stop at once.
- **Admin Sandbox page.** Every workspace with its size, last use and running servers, and Stop, Reset and
  Delete for each.
- **Unused workspaces.** One unused for N days (a setting, default 30) is flagged for cleanup on that page.
  Nothing is deleted automatically except at the end of a deleted room's grace.
- Deleting a workspace removes its volume, its socket directory (or network), its checkpoints and its
  package-set reference, so nothing leaks as the spike's networks did.

**Why.** Dev workspaces are large and long-lived; without visible controls they accumulate, and without a
grace period a mistaken room delete destroys work.
**Cost.** A deletion schedule and a few UI surfaces; backup storage for volumes in grace.

**Tests.**
- Deleting a chat leaves the room's workspace and its running servers untouched.
- Reset refuses without the typed room name, and a checkpoint from before the reset can be restored.
- Turn off dev, then on again: the files are the same.
- A deleted room's workspace is restorable on day 6 and gone, with every related resource, after day 7.
- A workspace past N days is flagged and still present.

## Prove first

Each of these is a claim the design leans on that was not tested. Run the check before planning the
component that uses it; if it fails, the fallback applies. Target: rootless Podman 5.7 on current Debian and
Ubuntu, cgroup v2.

| # | Claim | Check | If it fails |
|---|---|---|---|
| P1 | Rootless Podman cannot set XFS project quotas itself, and a root helper can set one on a volume directory that the container then observes | On an XFS mount with `prjquota`: try a size option rootless; then set a project and limit as root on a volume's directory, run `dd` and `df` in the container | If rootless can do it, drop the helper. If the helper's quota is not observed, use one filesystem image per workspace, mounted by the helper |
| P2 | Which of the listed syscalls Podman's default seccomp profile already denies for an unprivileged process | Run the probes of component 5 under the default profile and under ours | None; we ship our own profile either way. The result sizes the compatibility risk |
| P3 | `--userns=nomap` can be requested through the API the service uses, and costs one image copy per mapping, not per container | Create two containers with it through the Docker-compatible API; time both; inspect host ownership | Use the libpod API for creation, or an explicit uid map. If the copy is per container, leave nomap out of the default |
| P4 | Whether rootless Podman applies an AppArmor profile at all, and how one is named for a container | Load a test profile as root, request it rootless, read the process's `attr/current` | Document AppArmor as unavailable rootless and rely on seccomp plus the runtime option |
| P5 | gVisor and krun run under rootless Podman with our flags, and what they cost | Run the workspace suite and a package install plus a build under each; record times | Offer only the one that works; if neither, drop the option and say so |
| P6 | A no-network container can reach the proxy through a mounted Unix socket and an in-container forwarder that 10001 cannot signal or replace, and the service (in its own container) can reach the same socket | Build the forwarder; run installs for each toolchain through it; try to kill and impersonate it as 10001; measure container start against the spike's networked start | Fall back to one internal network and one proxy per workspace, deleted with the workspace |
| P7 | The sandbox user can be delegated cpu and io controllers and Podman can place containers under a named slice with limits | Add the delegation drop-in, create the slice, start containers in it, read the cgroup files | Enforce the install-wide budget by admission control alone |

Also confirm, while there, that a root exec in a container created with the six capabilities actually
holds them and a 10001 exec holds none (component 1 depends on it), and that the seal check reads the
effective capability set (the spike's bug).

## Build order

**Home tier: safe enough for one box at home.**

1. Workspace transport (the socket after P6, else the fallback network); dev profile and seal; agent as
   10001; root filesystem writable only by root; mount flags; seccomp profile.
2. Install by name through the service, with the tool and shims; package list in service state.
3. Dedicated storage filesystem check in setup; soft per-workspace cap; package-set cap.
4. Declared servers and service templates with data under `/workspace`, idle stop with wake, maximum age,
   concurrency cap; the room panel's Stop, Reset and Turn off dev; the admin Sandbox page; deletion grace.
5. Per-preview hosts with the `*.localhost` path and the wildcard-domain path; tickets, cookies,
   interstitial, the preview card.
6. Package layers (until then: live install, and a loud failure when packages are missing).
7. Today's allowlist gate, with the server-name check and the per-room network toggle, as the home default.

**Workplace tier: before about 300 people use it.**

8. Read-only TLS proxy with the per-install CA; write egress through approved tools (its own design). Home
   installs can switch to it from here.
9. XFS project quotas with the root helper.
10. Workspace cgroup slice and admission on the sum of limits.
11. nomap; AppArmor if P4 allows; the per-org runtime option.
12. Audit log of installs, egress verdicts, preview access and server starts; wildcard domain required for
    non-local installs.

Steps 1 and 2 go together: neither is safe without the other. Step 5 can move ahead of 4 if a preview is
needed sooner; previews must not ship on a shared host.

## The owner's decisions

Recorded here so planning does not reopen them.

1. **The agent is never root.** Installs are by package name only, through the sandbox service. No
   arbitrary root.
2. **Host changes.** A dedicated filesystem for sandbox storage now. The quota helper and cgroup delegation
   later, in the workplace tier.
3. **Egress.** Read-only by default, write through an approved Meshstead tool, with a per-install CA. This
   is required for workplace installs. Home installs start with today's allowlist gate and adopt the TLS
   proxy when it is built.
4. **Previews.** One host per preview on a wildcard domain and certificate for non-local installs, with
   `*.localhost` over a tunnel for simple ones.
5. **Stronger runtime.** gVisor or krun as a per-org option, off by default.

## Settled after the builder check (2026-11-12)

The builder's seven questions and three findings from use, folded into the sections above; in short:

1. **Transport** is home tier and step 1's foundation, gated by P6; the fallback network is the home
   transport if P6 fails. A seal change replaces containers once on upgrade, which is acceptable.
2. **Home egress** stays today's gate (*owner*), stated as not a data barrier, with a per-room admin toggle.
3. **Dev rooms.** Admins only (members can ask via a card later); reversible; the room's existing volume is
   reused, with ownership normalised to 10001 on start. Caps count as in component 8.
4. **Write egress and credentials** are out of the home tier and are their own later design (component 6).
5. **Checkpoints** carry the package set id and dependency directories; they do not carry declared servers or
   `.services` data. (Dependency directories revised 2026-11-16: `2026-11-16-workspace-undo-design.md`.)
6. **Preview hosting** is by Host header on the core's port, behind the operator's reverse proxy.
7. **Mounts.** `/workspace` exec; `/tmp` and `/dev/shm` noexec, nosuid, nodev; `HOME=/workspace`.
8. **Preview hand-off** (owner's test drive): a server-posted `preview` card, not a path typed by the agent.
9. **Service data** (live use): declared services keep state under `/workspace/.services`; templates for
   common services; the prompt says so (component 8). Previews expose declared server ports only.
10. **Lifecycle** (live use): the workspace belongs to the room; explicit Stop, Reset and Turn off dev; a
    7-day deletion grace; unused workspaces flagged, never auto-deleted (component 9).

## Left to the builder

- The proxy: which existing component to use or whether to write one, as long as it meets component 6's
  policy and tests. The cache's size and eviction.
- The forwarder's language and how it is placed in the image.
- Limits and periods: memory, CPU, pids, the idle period, maximum age, soft disk cap, package-set cap,
  concurrency caps. The spike's figures (4 GB, 2 CPUs, 1024 pids, 2 h idle) are a starting point.
- How disk usage is measured cheaply in the home tier.
- The shape of the install, server and wake operations in the sandbox protocol, and of the tools agents see.
- Where service state for package sets and declared servers lives, and its migration.
- The preview label scheme and how the host lookup is cached and invalidated.
- The root helper's interface and packaging, and what setup and the health check report about each host
  prerequisite.
- The UI for the workspace list, the wake page and the interstitial.
- Which extra tools go in the dev image, pinned, so that installs are rare in the first place.
