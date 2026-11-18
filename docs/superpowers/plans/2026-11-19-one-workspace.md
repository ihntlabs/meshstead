# One Workspace: Network, Toolchains and sudo in a Person's Own Workspace: Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: superpowers:subagent-driven-development (or superpowers:executing-plans). Steps use checkbox (`- [ ]`) syntax. Paste Block 1 of `/home/jeff/source/porchlight/.superpowers/briefs/idiom-gate.md` into every implementer brief for a task that touches Wolverine, Marten or Wolverine.HTTP code (E1-3a, E1-3, E1-7, E1-8), and Block 2 into every review prompt for those tasks. The gate does not apply to `src/Meshstead.Sandbox` (no Wolverine or Marten there).

**Revision 2.** Revision 1 was read on `origin/dev` a0f01a7; this revision merges `origin/dev` 350803b (docs only in between) and
applies the Fable review (`.superpowers/sdd/ws-fast-plan/review-1.md`, "sound with changes": MUST-FIX M1-M8, SHOULD-FIX S1-S8)
with the coordinator's rulings of 2026-11-18. "What changed in revision 2", at the end, lists each item. It replaces the D1 plan
(`docs/superpowers/plans/2026-11-18-d1-install-by-name.md`, PR #94, withdrawn).

**Goal (milestone 1):** in a person's private chat, the agent's workspace behaves like a normal Linux machine. It can `git
clone` over https, `npm install` / `pnpm install`, `pip install` / `uv pip install`, `dotnet restore` / `dotnet build`,
`sudo apt install`, start a dev server in the background and read its output in later commands. Every connection goes out
through the core's guard; the floors stay invisible.

**Decisions already taken by the owner (2026-11-17/18), not reopened here:**
1. **One workspace, one image.** No "dev workspace" tier, no "Turn on dev" switch, no second image.
2. **Network through the egress guard.** The org switch is a plain on/off with an audit row, **default on** for private
   workspaces. The floors (no LAN, no special addresses, no Meshstead services, no secrets in names) are invisible. The
   connector floor is merged (#101); the forwarder (E1 Task 5) is built on `feat/egress-5` and its security review is redone.
3. **Toolchains in the one runtime image:** today's Node 24, Python 3, git, curl, jq, plus the spike's set: the .NET 10 SDK,
   pnpm, uv, build-essential, ripgrep, sqlite3, socat, mise. About 1.6 GB, stored once, inside the H6 store (live: a 100 GB
   XFS loop file with `prjquota`).
4. **Identity:** the normal user `agent` (uid 10001; volumes unchanged) with **passwordless `sudo`** (setuid `sudo` in the
   image), which requires dropping `no-new-privileges` from those containers, deliberately. A writable root layer so apt works;
   packages survive a stop and start in the layer, and a dpkg hook plus a replay list covers a new container. D0's seccomp, the
   CPU, memory and pids limits and the unprivileged host user stay. The D1 install tool and its build helper are dropped.
5. **No network interface at all:** the only way out is the forwarder's socket, so unsetting the proxy variables, even as
   root, bypasses nothing.

**Coordinator rulings on the review (2026-11-18, under the owner's delegated rules), applied here:**
- **Capabilities follow the key (review S1, "Q3").** Only a person's own workspace (key `p-`) gets sudo in milestone 1. A
  shared room's workspace (`r-`) and a scheduled check's scratch (`s-`) keep today's flags: uid 10001, no capabilities, read-only
  root, `no-new-privileges`. Network is the org switch's for `p-` and `r-` alike (the rooms-network ruling above); `s-` never has it. Root in a shared workspace would let one person's agent plant code
  outside `/workspace` for the next person's command, which voids E1-6's planted-profile floor between people.
- **sudo-root is accepted for milestone 1** on the single-owner install (review "Q1"); the README says plainly that container
  root is the sandbox account on the host. `--userns=nomap` is a plan of its own, not this milestone.
- **`KILL` is a seventh capability** and the killer runs as `0:0` (M2).
- **The sandbox's attempt cap stays** (M3); the byte-ceiling cut stays.
- **The `curl … | sh` card is dropped in private workspaces** (review "Q2"), in E1-7, and then **everywhere** (the rooms-network
  ruling: the rule is deleted). No other terminal rule changes in this milestone.
- **Memory:** 2 GB per container by default, helpers keep today's limits, and a total cap as a recommended host step (M7, "Q4").
- **W3 (the replay) is the first to cut, not W4** (M8).

**Owner ruling (Jeff, 2026-11-18, rooms network; branch `feat/rooms-network`), applied here:** "Hermes is the guiding star": a
shared room has the reach of a private chat, and shared rooms must not be crippled. So a **shared room's workspace (`r-`) has
network through the egress guard, without sudo, under the same org switch** that governs private chats, and so does a person's
workspace serving a shared room (an audience of one). The gate's `SharedRoom` refusal is deleted and E1 Task 13 (the room switch,
its acknowledgement and route) is deleted. Sudo stays a person's own workspace's alone, and a room's workspace keeps the read-only system root: a floor between people
for system paths only, unchanged. The room's files and settings, `$HOME` included, are shared by everyone in it, so a
setting one member's agent leaves there (`~/.gitconfig` `core.fsmonitor`, `~/.npmrc` `script-shell`, `pip.conf`, `~/.curlrc`)
is honoured by the next member's command (the rooms-network review probed it on real Podman); accepted under this ruling. The `pipe-to-shell` card is deleted (branch `feat/rooms-network-pipe-deletion`) (it asked only in a room's workspace,
where, with no sudo, the pipe can only touch the shared volume); it was one of the three hardline rules of approval modes §3 item 4
("Decided (Jeff, keep)"), reversed by the owner's ruling of 2026-11-18 ("If it gets in the way, remove it"). No card, rule or mark is added for a networked command after outside content in a
shared room (the owner dropped the "for this reply" card). Where the text below says shared rooms have no network, or keeps the
`curl … | sh` card in shared rooms, this ruling replaces it.

**The guardrail test** (owner, 2026-11-17, in every brief and review): can the owner recover from the worst case (undo,
backups, audit)? Then don't gate it, log at most. Does the harm land on another person or a secret? Then a deterministic,
invisible floor is justified. A gate that fails both is a handicap: drop it. Privacy scoping between people stays.

## Scope

**Milestone 1 is:** a person's own workspace (`p-` keys) used from their private chat, with network on (and, by the rooms-network
ruling, a shared room's workspace with network and no sudo), the one image, the
private profile with sudo, the package list and its replay, idle stop, the org switch (default on), the prompt, and the proof
(an automated end-to-end test plus a live smoke and the H5 load check on a throwaway stack).

**Milestone 1 is not:** sudo in shared rooms (a floor, not a deferral), plain HTTP and other ports (E1 Task 12;
apt is moved to https instead), the footer (E1 Task 14), the invisible-character strip (E1 Task 15), the outside-content signal
from commands (Cut 4), internal destinations for workspaces, declared servers and previews, per-workspace quotas (the
multi-team tier's quota helper), restic undo, `--userns=nomap` (its own plan). None of these blocks a person using milestone 1.

## Step 0 facts

**Laptop probe (reviewer, Podman 4.9.3, kernel 6.6; every bullet but the last was confirmed on APPSVR2's Podman 5.7 by the spike, below):**
- A command run as 10001 in a container made as `0:0` with the six capabilities, D0's profile and no `no-new-privileges`:
  `CapInh`, `CapPrm`, `CapEff`, `CapAmb` all zero; `CapBnd` the six; `NoNewPrivs 0`; `Seccomp 2`.
- `sudo -n true` and `sudo -n -i id` succeed with the six: **`AUDIT_WRITE` is not needed**, and D0 does not get in sudo's way.
  Under sudo, `CapPrm = CapEff = CapBnd`.
- Podman's inspect reports `CapAdd=[]` and `CapDrop` = its default set minus the added ones (as DP0 recorded). What the seal
  compares on 5.7, and its spelling, is in the spike's fact 3 below.
- As root: `unshare -U`, `unshare -m`, `mount -t tmpfs`, `chroot`, `mknod` are all refused; writing `memory.max` or `pids.max`
  is refused with `Read-only file system`, and **only the read-only mount refuses it** (the files are container root's).
- As root without `KILL`: `kill` and `pkill` of a 10001 process are refused.
- `timeout 2 sudo sleep 30` as 10001 ends at 2 s: 10001 can signal the `sudo` front process and sudo relays TERM.
- As root, appending 100 MB to `/etc/hosts` **succeeds and lands on the host**: `/etc/hosts` and `/etc/hostname` are read-write
  binds from the engine's runtime folder (`/run/user/<uid>/containers/…/userdata`, a tmpfs); host tmpfs use went 1 MB → 96 MB.
- A root-made 0700 folder and 0600 file in `/workspace`: owned on the host by the account running Podman; as 10001, `cat`,
  `ls` and `rm -rf` are refused.

**Step 0 facts, from the spike** (`.superpowers/sdd/ws-spike/report.md`, 2026-11-18; run as the login user, rootless, on
APPSVR2's real Podman, with D0's seccomp profile from `origin/dev` 350803b, unchanged):

| Fact | Value |
|---|---|
| Podman / OCI runtime | 5.7.0 / **runc 1.4.0 (not crun)**; netavark + pasta |
| Kernel / OS | 7.0.0-43, Ubuntu 26.04.1; cgroups v2, systemd; `user@1000.service` delegates `cpu memory pids` |
| Rootless map | in the container `0 1000 1` / `1 100000 65536`; Yama `ptrace_scope` 1 |
| Podman's default capabilities | CHOWN DAC_OVERRIDE FOWNER FSETID KILL NET_BIND_SERVICE SETFCAP SETGID SETPCAP SETUID SYS_CHROOT |
| Host | 29.9 GB RAM, 24 CPUs, 8 GB swap; the login slice has `MemoryMax=infinity` |
| Runtime folder | `/run/user/1000` is a tmpfs of **2.9 GB** (logind's 10%) |

Facts the plan relies on:
1. The shape works (user `0:0`, `CapDrop ALL`, the seven added, D0's profile, no `no-new-privileges`, writable root, `--network
   none`, `--init`, 2 GB with no swap, 1024 pids, 2 CPUs; also created through the Docker-compatible API). A command run as
   `10001:10001` holds no capability (Inh/Prm/Eff/Amb 0; `CapBnd` 0xdb with six, 0xfb with seven; `NoNewPrivs` 0; `Seccomp` 2).
2. **`sudo` works with the six; `AUDIT_WRITE` is not needed**; `sudo -i` works, with or without a tty; under sudo `CapPrm = CapEff =
   CapBnd` = the set. The seven ran through the kill rows.
3. **What the seal compares:** libpod and the compat API both report `CapAdd: []`; `CapDrop` = Podman's default set minus the kept
   capabilities, and the compat spelling (what Docker.DotNet reads) has **no `CAP_` prefix** (with seven: `NET_BIND_SERVICE`,
   `SETFCAP`, `SETPCAP`, `SYS_CHROOT`); the effective set is the default set minus `CapDrop`. `SecurityOpt` is exactly
   `['seccomp=<path>']`; also `User` `0:0`, `Init` true, `ReadonlyRootfs` false.
4. Root in the container is refused: `unshare -U/-m/-n/-p`, `mount`, `chroot`, char `mknod` (a FIFO is allowed), `ip link add`, raw
   sockets, `keyctl`, `setcap` and file capabilities, `dmesg`, `date -s`, `ptrace` of processes it did not start, another uid's
   `/proc/<pid>/mem` and `environ`, raising rlimits, negative nice. Only `lo` exists; a connect gives `ENETUNREACH`.
5. The cgroup limit files are read-only **only because of the `ro` mount** (container root owns them); `mkdir` of a child cgroup
   is `EROFS`.
6. The 2 GB limit with no swap is enforced under rootless, for 10001 and for sudo root (a 3 GB allocation dies at 2000 MB).
7. A timed-out `sudo sleep` ends cleanly under the runner's Wrapper (exit 124, nothing left; sudo relays TERM).
8. **The kill path needs the killer as `0:0` and the `KILL` capability, both.** Without `KILL`, root's `kill` of a 10001 process is
   `EPERM`; a 10001 killer cannot signal root processes. The immediate (abandon) path on a mixed group leaves the 10001 members
   alive as `0:0` without `KILL`, and the root members alive as 10001.
9. apt with postinst scripts, `policy-rc.d`, `dpkg-reconfigure`, `useradd`, `chown`, `sudo -u`, `sudo npm -g`, `sudo pip`, venvs
   all work (apt ran with pasta, not through the guard). `apt install nodejs npm python3-pip python3-venv` took 37 s.
10. Root-layer packages survive a container stop and start (nginx, node, a pip package).
11. `/etc/hosts` and `/etc/hostname` are read-write binds from `/run/user/<uid>/containers/overlay-containers/<id>/userdata/`
    (the tmpfs); `/etc/resolv.conf` under `--network none` is **not** a host bind (it lands in the overlay layer). A read-only
    bind of a host file at `/etc/hosts` replaces the engine's: `getent` works, root's write is `EROFS`, `umount` and remount are
    refused. A read-only `/etc/hostname` bind was **not tried**. `containers.conf` `no_hosts = true` works; `no_hostname = true`
    did not remove the hostname bind.

The capability-report spelling the seal compares (Decided, R8): `CapAdd` is `[]`; `CapDrop` is exactly Podman's default set minus
the seven, written without `CAP_` in the compat API; `SecurityOpt` is exactly the seccomp entry (plus none for `no-new-privileges`
on `p-`).

**Rulings the facts force.** Each is **Decided (coordinator, 2026-11-18, from the spike)**:
- **R1. `sudo` drops the environment** (`env_reset`, `secure_path`: the proxy variables, `PYTHONNOUSERSITE`, `DOTNET_NOLOGO` are
  gone, `HOME=/root`, `PATH` loses `/workspace/.dotnet/tools`; so `sudo npm i -g`, `sudo pip`, `sudo curl`, `sudo git` get no
  proxy and no network). W1's sudoers file adds `Defaults env_keep += "http_proxy https_proxy HTTP_PROXY HTTPS_PROXY no_proxy
  NO_PROXY NODE_USE_ENV_PROXY PYTHONNOUSERSITE DOTNET_NOLOGO DOTNET_CLI_TELEMETRY_OPTOUT"` (tested by the spike for `sudo` and
  `sudo -i`; `visudo -c` passes). One pinned row: a `sudo`'d command still sees the proxy variables.
- **R2. Ports below 1024:** nobody, root included, can listen there (no `NET_BIND_SERVICE`; `ip_unprivileged_port_start` is 1024).
  W2 tries `Sysctls: net.ipv4.ip_unprivileged_port_start=0` through the compat API **once**, with a real-Podman row; kept if it
  works, dropped if not, and then W5's README and prompt say dev servers use ports 1024 and up. Not blocking.
  **W2 result (2026-11-18, APPSVR2 Podman 5.7):** it works through the compat API (10001 binds `127.0.0.1:80` in a private
  workspace; a shared one is refused): **kept**, private keys only. Podman 5.7 reports no sysctl in either inspect, so the seal
  cannot compare it; a container without it only refuses ports below 1024. W5 need not say "1024 and up".
- **R3. `/etc/hosts` and `/etc/hostname`** are read-write binds on the sandbox account's runtime tmpfs that root can fill (20 MB
  to `hosts` landed on the host tmpfs). The fill is bounded per container by its memory limit (a 64 MB container stopped at a
  65,720,320-byte file); a full container then refuses **every** exec until it is removed (runc never gets its ready signal); a
  **stopped** container keeps the fill. Keep revision 2's approach: read-only binds of fixed core-owned `hosts` and `hostname`
  files (the `hosts` bind is proven), with the image's `hosts` listing `localhost` and `Hostname` = `localhost` so `sudo` does not
  warn `unable to resolve host` (it does on every call otherwise). **W2 result (2026-11-18): the read-only `hostname` bind
  holds** on the sandbox's own create path (compat `Mounts`, type `bind`, read-only, from the service's folder): the engine does
  not add its own, root's append gets `Read-only file system`, `umount` is refused, `rm` gets `EBUSY`, `sudo` is silent and the
  name is `localhost` (`PrivateProfileTests`). **A third engine bind from the same tmpfs, `/run/.containerenv`, was read-write**
  (review of W2, finding 1: root wrote 8 MiB into it while the seal matched): it is replaced the same way by a read-only bind of
  an empty fixed file, and a pin in `nothing_of_the_host_or_the_core_is_mounted` (private) refuses any read-write bind but the
  volume outside `/proc`, `/dev` and `/sys`. With both, closed; no residual, no release-checklist item. No `containers.conf` host step.
- **R4. The kill path** is confirmed on 5.7 (review M2). Keep the killer as `0:0` and `KILL` as the seventh capability. W2 adds a row for
  the immediate (abandon) path on a mixed group (10001 and root members) beside the timeout path. `kill -KILL -- -pgid` exits 0
  even when it signalled part of the group: **the tests check that the processes are gone, never the exit code.** A root
  `setsid` child escapes every group kill (a 10001 one does today); only removing or stopping the container ends it. Accepted.
- **R5. Command execs stay `Tty = false`:** with a tty, `sudo`'s `use_pty` moves the command out of the wrapper's process group,
  and the group kill misses it. One pinned row.
- **R6. `pip install` and `npm install -g` as typed fail** (`pip --user`: PEP 668; `npm -g` as 10001: `EACCES`). The image makes
  both work with the settings in system config files instead of `ENV`, because the seal compares the container's whole
  environment and **an image `ENV` appears in the container's inspected `Env`** (`SealFlags.Difference` counts every non-engine
  entry; only `PATH=` is read from the image). W1 writes `/etc/pip.conf` (`[global]` `break-system-packages = true`) and **`/usr/local/etc/npmrc`**
  (`prefix=/workspace/.npm-global`; **W1 probe, accepted by the coordinator 2026-11-18:** npm does not read `/etc/npmrc`, its global file is
  `<prefix>/etc/npmrc` and the prefix starts as node's folder, `/usr/local`), and the image's `ENV PATH` gains `/workspace/.npm-global/bin`
  (the one `PATH` entry the seal already carries). **pip needs more than the config file** (W1 probe): every workspace sets
  `PYTHONNOUSERSITE=1`, which takes pip's user-install fallback away, so as 10001 it tries the system `dist-packages` and gets
  `EACCES`. The image makes the system purelib folder and `/usr/local/bin` owned by 10001 (accepted by the coordinator for private
  workspaces: in `p-` the agent already holds passwordless `sudo`, so this adds no boundary; the planted-`sitecustomize` floor is about the
  user site and `/workspace`, which `PYTHONNOUSERSITE` still closes, and it is **not** dropped). The limits: it works only where the root is
  writable (`p-`; shared and scratch workspaces keep the read-only root and fail as today); pip packages live in the container's layer
  while the container exists and are **not** in the replay list (W3 replays apt only), so the README and W5's prompt say "only `/workspace` is
  kept; use a venv under `/workspace` for what must stay". **`pip install` as typed does not cover a package that installs data files**
  (review of W1, finding 2: a local wheel with a `.data/data/share/...` entry fails with `EACCES` on `/usr/local/share`; real cases are
  `ipykernel`, `jupyterlab`, `notebook`): ownership is **not** widened (`/usr/local/share` holds `ca-certificates`, `/usr/local/etc` holds the
  npmrc), and the README and W5's prompt say "a package that installs data files needs a venv under `/workspace` or `sudo pip install`".
  **The ownership is safe only while every workspace with a writable root gives 10001 passwordless `sudo`** (review of W1, finding 5): root's
  Python loads `.pth` files from the purelib folder, and `sudo`'s `secure_path` searches `/usr/local/bin` first, so a file the agent puts in
  either runs as root under `sudo`. A change that withdraws `sudo` from a workspace with a writable root must withdraw this ownership with it.
  The test pins the owned set exactly (the two folders) so a widening is a reviewed change. The pinned counts **stay** (sealed seven, private and shared fourteen), and `env_keep` needs neither
  variable. Had `ENV` been used, every set would carry two more (sealed nine, private and shared sixteen). `sudo pip` and `sudo
  npm -g` read the same files, so root installs follow the same prefix (root-owned files under `/workspace`, as the volume
  story says). W5's prompt mentions venvs.
- **R7. Memory:** keep 2 GB per container. Two containers at 2 GB can fill the 2.9 GB tmpfs (R3's residual). The `MemoryMax=20G`,
  `MemorySwapMax=0` host step on the sandbox account's `user@<uid>.service` stays: the container's cgroup sits under
  `user@<uid>.service/user.slice` on the login account, so the slice limit bounds all containers. **Confirmed by analogy; verify
  with `systemctl show user@<uid>.service -p MemoryMax` after applying it at deploy.**
- **R8. runc 1.4.0** wherever revision 2 assumed crun; the seal's spelling is above.
- **R9. The spike's limits:** the `meshstead-sandbox` account was not touched (its tmpfs size and slice not read; live figures may
  differ); apt, npm and pip ran in a second container with `--network pasta`, not through the egress guard; `dotnet` was skipped; the
  tmpfs was not filled to 2.9 GB (the bound was shown on a 64 MB container); the sysctl and the read-only `hostname` bind were not
  tried through the compat API.

Laptop facts are marked "laptop Podman 4.9.3; confirmed on APPSVR2 by the spike" where the plan relies on them.

## Architecture (what changes, in one screen)

- **Three flag sets, chosen by the key** (E1-6's profile record, widened):
  - **Private** (`p-`): created as user `0:0` (the init process and the forwarder are container root); every command runs as
    `10001:10001` and holds no capability until it runs `sudo`. `CapDrop ALL`, `CapAdd` CHOWN, DAC_OVERRIDE, FOWNER, FSETID,
    SETUID, SETGID, KILL (the seven; no `AUDIT_WRITE`, confirmed on APPSVR2's Podman 5.7 / runc 1.4.0 by the spike). **No
    `no-new-privileges`.** D0's seccomp option. A **writable** root. `--network none`. `Hostname` `localhost`. Mounts: the volume at
    `/workspace`, its own egress folder read-only at `/run/meshstead` (E1-6), and **read-only binds** of three fixed files the
    service writes (`hosts`, `hostname` at their `/etc` paths, and an empty file at `/run/.containerenv`), in place of the
    engine's writable ones on the runtime tmpfs (Risk 2; proved by W2, Step 0 R3; `.containerenv` added after W2's review).
  - **Shared** (`r-`): E1-6's workspace profile as planned there: today's flags (10001, no capabilities, read-only root,
    `no-new-privileges`), the egress folder mount, network under the org switch (the rooms-network ruling).
  - **Sealed** (`s-`, scheduled checks): today's flags and no mount, as E1-6 says.
- **One image** (W1) for all three: toolchains, `sudo` and its sudoers file, apt over https through `127.0.0.1:3128`,
  `policy-rc.d`, the dpkg hook and the replay script, the forwarder. In a shared or sealed container, `sudo` refuses because
  `no-new-privileges` is set.
- **Packages persist** in a private container's layer while the container exists. The idle reap **stops** private
  containers instead of removing them (W4). When a private container is made again (a seal change, an image rebuild, an undo's
  restore), the first command that has network replays the list (W3, first to cut).
- **The network** is E1's path: forwarder → socket → the sandbox's framing and attempt cap → the core's gate (one decision
  before any lookup) → `GuardedConnector` with the floor. Only while a command runs.
- **The switch** is `Organization.WorkspaceNetworkOff`, false (on) by default, plain on/off by an admin with an `OrgAudit` row;
  off cuts every open relay at once.

## Global Constraints

As the E1 plan's (branches, foreground commands on APPSVR2, tests first), with these changes:
- **Branches:** a worktree from a freshly fetched `origin/dev` per task, branch `feat/ws-<task>`, PR to `dev`. Never stack.
- **Commands:** .NET through `R=/home/jeff/source/porchlight/.superpowers/remote-test.sh` (`$R <wt> tests/<project>
  --filter-class "*X*"`, the full suite of each touched project before a commit); web through
  `/home/jeff/source/porchlight/.superpowers/remote-web.sh`. Nothing heavy on the laptop. Codegen on a scratch copy after a
  task that adds or changes an endpoint or handler (E1-3a, E1-3, E1-8), as E1 says.
- **Tests, sized to risk** (no sprawl):
  - **Floors get full mutation proofs:** the egress path (E1-3, E1-4, E1-6), the private profile (W2: sudo, the bounding set,
    `no-new-privileges`, the kill path, the seal, the `/etc` binds), the switch's cut (E1-8). Rows marked **(S)**.
  - **Plain code** (the image, the replay, idle stop's bookkeeping, the prompt, the admin card) gets one or two named mutations by
    the implementer and at most six sampled by the reviewer; a surviving mutant there is noted and accepted.
  - Fix a weak test by tightening its assertion or deleting it; prefer one table-driven theory. Every PR reports named-test
    counts before and after.
  - **Bobcat specs** (`docs/testing.md`) for every new Web test that states a rule: E1-8's switch, E1-7's private-chat card
    rule, the shared-room network spec (rooms-network). Sandbox and Core tests stay plain xUnit.
- **No real network in automated tests** (E1's fakes: the strict resolver, loopback upstreams with a test CA). No loopback Debian
  archive is built: apt through the proxy is pinned by W1's file test and proved by L1. Only L1 reaches the internet, on a
  throwaway stack, with the owner's go.
- **Test images** are tagged by a hash of their build context (the fix on `feat/egress-5`, 4383916), never a shared tag; the
  bigger image makes a first build take minutes.
- **Review:** every task gets an Opus review with a "what can be deleted" pass. **T3 deep reviews** re-run the (S) mutations:
  E1-3, E1-4, E1-6, W2. There is no CI and none is added.
- **Host:** no task runs anything as root or as the sandbox user, or touches `/srv/porchlight` outside the deploy routine.

## Binding points

- **W2: the agent has no capability until it runs `sudo`.** Every exec into a private container that runs the agent's code
  passes `User = "10001:10001"` explicitly and `Tty = false` (Step 0 R5). The only `0:0` execs are the killers (`GroupKiller` and the plain group KILL), which
  run fixed text with the group id as their argument. Nothing else in the image is relied on to be setuid.
- **W2: in a private workspace the programs the sandbox runs inside it are the agent's to replace** (review of W2, finding 2):
  the wrapper's `sh`, `timeout`, `cat`, the killers' `bash` and `kill`, the file tools, the listings, the undo fingerprint, the zip
  and export scripts. 10001 owns `/usr/local/bin` (a planted `/usr/local/bin/sh` ran in place of the runner's bare `sh`), and
  with `sudo` root can replace `/bin/bash` and `/usr/bin/kill`. So in `p-` the timeout and the group kill are cooperative against
  the workspace's own agent, the undo fingerprint can read "unchanged" when files changed, and the zip's size is the script's word;
  what binds the agent is the container's limits and its removal. **This is acceptable only because the workspace has one
  person, and must never be extended to a shared key.** Card (not built): count the streamed zip host-side (`SandboxApi.cs`
  `Send`) and cut it past `ZipLimit` plus the zip's overhead.
- **W2: what root in a private container still cannot do** (one (S) theory): make a user namespace or a mount, `chroot`,
  `mknod`, add a network interface or reach any address with the proxy unset, write its egress folder, raise its own memory or
  pids limit, write `/etc/hosts`, `/etc/hostname` or `/run/.containerenv` (W2 proved the binds; Step 0 R3), see a host path but its volume,
  gain a capability outside the seven.
- **W2: capabilities follow the key.** Only a `p-` key's container has the seven, a writable root and no
  `no-new-privileges`; `r-` and `s-` containers are exactly today's flags plus E1-6's mount rule. A container whose flags
  belong to another key's set differs from the seal.
- **E1-3, E1-4: the core decides before any lookup; the key is the socket's; attempts are capped before any work, in the
  sandbox and in the core; no platform secret in a container** (E1's binding points, unchanged).
- **W2, E1-6: one seal, exact.** A container that differs in user, the effective capability set, `no-new-privileges`
  (absent on `p-`, present on `r-` and `s-`), seccomp, root-filesystem mode, mounts or environment is replaced at its next use.
  Checkpoint helpers keep `no-new-privileges`, their four capabilities and today's limits.
- **W3: a replay never reads more than package names and never reports agent text.** It runs as 10001 through `sudo -n`, in the
  workspace's own container, only inside a command whose network window is on; it reports counts only.

---

## The tasks

### C0 [Sonnet]: The connector floor's compose settings, now

The floor is merged (#101) but `deploy/compose.yaml` sets neither of its settings, so on the live install `web_fetch`'s floor does
not cover the compose bridges or the host's own address. Pulled forward from E1 Task 4. **Start now; deploy with the next deploy.**

**Files:** `deploy/compose.yaml` (core: `Meshstead__Egress__FloorFromInterfaces: "true"`, `Meshstead__Egress__HostAddresses:
"${MESHSTEAD_HOST_ADDRESSES:-}"`); `README.md` (the `.env` line; "leave `FloorFromInterfaces` off on bare metal"; and, for a host
with a public address, that `MESHSTEAD_HOST_ADDRESSES` must be set, since only private ranges are refused without it);
`tests/Meshstead.Sandbox.Tests/Seal/ComposeSealTests.cs` (one row).

**Test:** `the_core_runs_with_the_connector_floor_settings`. Mutation: drop either key → red. **Host step:** the host's address in
the live `deploy/.env` (covered by the owner's deploy go). The `:-` default means a missing key never stops the stack.

Commit `fix(deploy): the core runs with the connector floor's settings`.

---

### E1-5 [Sonnet rebase; Opus security review redone]: The forwarder

Built on `feat/egress-5` (b360077, 4383916: the forwarder, the content-addressed test-image tag), its review lost. Rebase on
fresh `origin/dev`, push, and run the security review again against E1 Task 5's text. No scope change. Under W2 a private
container's forwarder runs as container root (its command, user `0:0`); `pkill_python_does_not_stop_the_forwarder` stays, and
`the_forwarder_file_is_root_owned_and_not_writable_by_10001` now says nothing about a `sudo` user (noted, not a defect: root
replacing it harms only that workspace, as E1 accepts). **Start now; merge first** (every sandbox task wants the tag fix).

---

### E1-3a [Opus]: The gate's interfaces, first

A small first PR so E1-4, E1-7 and E1-8 run beside E1-3 instead of after it. **Start now.** Contents only: `EgressWire`
(preamble, answer, the refusal and end enums, their sentences), `IEgressPolicySource` and `EgressPolicy`, the `EgressWindows`
surface (`OpenAsync`, `Register`, `CutOrg`, the record type) with a no-op body, `Organization.WorkspaceNetworkOff`, the options
class. Tests: `EgressWireTests` (the round trip and the malformed shapes), nothing else. Merged after an Opus review; T3 is for E1-3.

### E1-3 [Opus, T3]: The core's egress gate (as E1 Task 3, with one cut)

As E1 Task 3 revision 3, on E1-3a. **Cut:** the per-command byte ceilings (`DownBytesPerCommand`, `UpBytesPerCommand`,
`DownLimit`, `UpLimit`, `the_download_ceiling_cuts_a_connection_and_says_so`). The relay streams (64 KiB each way), the ceilings
never bounded the disk, H6 now protects Postgres, and the open cap, the idle timeout and the command window still bound a
connection. **Kept:** the core's attempt cap and every other (S) row. `internalDestinations` stays an empty parameter.
**Default on:** the policy source reads `OrgOn` as `!Organization.WorkspaceNetworkOff`, so an org stored before the field is on.

---

### E1-4 [Opus, T3]: The sandbox's sockets and parser, compose and the host step (as E1 Task 4)

As E1 Task 4, after E1-3a. **Nothing cut** but C0's two settings (already done). The sandbox's own attempt cap stays, with its
(S) row `a_flood_is_capped_before_the_core_is_dialled`: it is the only bound on connections waiting in the sandbox service, which
runs every workspace's commands on 1 CPU and 512 MB, and the socket is 0666.

**Host step** (covered by the owner's deploy go): as the sandbox user, `install -d -m 0700
/home/meshstead-sandbox/.local/share/meshstead/egress` (persistent, not under `/run/user`); `MESHSTEAD_EGRESS_TOKEN` (32+ random
characters) and `MESHSTEAD_EGRESS_DIR` in the live `deploy/.env`.

---

### W1 [Sonnet; Opus review]: The one image

**Start now** (rebases on E1-5's Dockerfile change, whichever merges first).

**Files:** `deploy/sandbox-runtime.Dockerfile`; `deploy/workspace/` (new: `sudoers-agent`, `apt-proxy.conf`, `npmrc`,
`record-packages`, `replay-packages`, `policy-rc.d`, `hosts`, `hostname`); `README.md` (the image section); the two
test build contexts (`PodmanFixture.cs`, `SandboxEndToEndTests.cs`) gain the folder. Test: Sandbox `Seal/RuntimeImageTests.cs` (new).

**Contents:**
- **Toolchains, pinned:** the .NET 10 SDK copied from `mcr.microsoft.com/dotnet/sdk:10.0` by digest, with `libicu76` from Debian
  (`dotnet` fails without ICU); `uv` from `ghcr.io/astral-sh/uv` by digest; pnpm by exact version through npm; mise as a pinned
  release binary checked against its published SHA-256 (no `curl | sh` in the build); from Debian: `build-essential ripgrep
  sqlite3 socat unzip xz-utils less file sudo ca-certificates`. Base images by digest.
- **sudo:** `/etc/sudoers.d/agent` (root, 0440): `agent ALL=(ALL) NOPASSWD: ALL` and
  `Defaults env_keep += "http_proxy https_proxy HTTP_PROXY HTTPS_PROXY no_proxy NO_PROXY NODE_USE_ENV_PROXY PYTHONNOUSERSITE
  DOTNET_NOLOGO DOTNET_CLI_TELEMETRY_OPTOUT"` (**Decided, R1:** `sudo` otherwise drops the environment; `visudo -c` passes with it).
- **apt:** every `URIs:` line of `debian.sources` rewritten to `https://` (after `ca-certificates`), so apt needs only `CONNECT` to
  443; `/etc/apt/apt.conf.d/95meshstead-proxy` sets `Acquire::http::Proxy` and `Acquire::https::Proxy` to
  `http://127.0.0.1:3128`; `/usr/sbin/policy-rc.d` exits 101, so an install starts no service.
- **The list:** a dpkg `Post-Invoke` hook (`record-packages`, the spike's) writes `/workspace/.meshstead/packages.txt` = the
  packages marked manual beyond the image's own (`/etc/meshstead/base-packages.txt`, written at build), and leaves the folder and
  the file owned by 10001. `replay-packages` (root, 0755; run as `sudo -n` by W3) reads at most 500 lines and 64 KiB, keeps lines
  matching `^[a-z0-9][a-z0-9+.-]{0,98}[a-z0-9+]$`, runs `apt-get update -q`, drops names `apt-cache show` does not know (a
  local `.deb`, a third-party source's package), installs the rest with `apt-get install -y -q --no-install-recommends --`,
  writes the stamp `/var/lib/meshstead/replayed` in the root layer on success, and prints one line of counts only (installed,
  skipped, unknown, seconds, ok).
- **Fixed `/etc` files** for W2's read-only binds: `hosts` (`127.0.0.1 localhost`, `::1 localhost`), `hostname` (`localhost`, to match
  W2's `Hostname`, so `sudo` does not warn `unable to resolve host`), no `resolv.conf` (**Decided (coordinator, 2026-11-18, from the spike):** deleted; under `--network none` the engine does not
  bind it from the runtime folder, and root's writes there land in the overlay layer, harmless). The service writes
  them once beside the seccomp profile (W2). The image also ships an `/etc/hosts` (trixie-slim has none).
- **Tool settings without env files** (E1 runs `bash --noprofile --norc`): **`/usr/local/etc/npmrc`** (not `/etc/npmrc`, which npm ignores: `update-notifier=false`, `fund=false`,
  `prefix=/workspace/.npm-global`); `/etc/pip.conf` (`[global]`, `break-system-packages = true`) plus the system purelib folder and
  `/usr/local/bin` owned by 10001 (R6: with `PYTHONNOUSERSITE=1` pip has no user site; works only where the root is writable, i.e. `p-`;
  packages live in the container layer and are not in the replay list); the image's `ENV PATH` is the system folders **first** and then
  `/workspace/.local/bin`, `/workspace/.npm-global/bin`, mise's shims and `/workspace/.dotnet/tools` (written out; `~` does not expand
  in `ENV`; **after** the system folders so a file planted under `/workspace` cannot shadow a system command, which means mise's shims
  do not override the system `node` or `python3` on `PATH`; `mise exec` and `mise run` do). **Decided, R6:** `pip install` and `npm install -g` as typed fail on the stock image (PEP 668; `EACCES`), so the two
  files make them work. They are files, not image `ENV`, because an image `ENV` is part of the container's inspected environment
  and the seal's pinned counts (sealed seven, private and shared fourteen) would grow by two; as files they stay. No other image
  `ENV` is added. Telemetry off goes in the seal's environment (W2).
- `LABEL meshstead.workspace-image="1"`.

**Files added to the list above (W1):** `pip.conf` and `apt-record.conf` (the dpkg hook's apt setting) beside the others; the test image's content-addressed tag
(`tests/Shared/SandboxImageBuild.cs`) lists the context from the Dockerfile, `egress-forwarder.py` and every file of `deploy/workspace/`, so a
file there is in the build and in the hash (`ImageTagTests`).

**Tests (as built: seven methods, 18 rows):** `RuntimeImageTests.the_image_has_its_toolchains` (rows: `dotnet --version`, `pnpm`,
`uv`, `rg`, `sqlite3`, `gcc`, `mise`, `socat -V`, `node`, as 10001); `the_apt_and_sudo_files_are_root_owned_and_strict` (sudoers 0440
and `visudo -c` passes; `/etc/apt` not writable by 10001; 10001 owns exactly the two pip folders outside `/workspace`; every source `https://`; both apt proxy lines present); `sudo_keeps_the_proxy_variables` (R1; a container made with the proxy,
`NODE_USE_ENV_PROXY` and telemetry variables set, and the caller's `LD_PRELOAD`, `PYTHONPATH`, `NODE_OPTIONS`, `BASH_ENV`, `PERL5LIB` and
`LD_LIBRARY_PATH` set too: `sudo env` and `sudo -i env` show each of the ten kept names and nothing else of the caller's, and `sudo pip` and
`sudo npm` reach the proxy); plus one fact, `pip_install_and_npm_global_work_as_typed` (**Decided, R6, accepted by the coordinator:** proves the config-file route on a real image;
`pip install` and `npm install -g` as typed, a local wheel (with a console script, which it runs: that is what needs `/usr/local/bin`) and a
local tarball, no network, both as 10001 and under `sudo`; the global lands under `/workspace/.npm-global`; run with `PYTHONNOUSERSITE=1` in the container's environment, as the real one has it). As built, three more
methods: the package list's hook (a local `.deb`: it lands in `/workspace/.meshstead/packages.txt`, alone, owned by the agent), the fixed `hosts`
and `hostname` files (bound read-only: `sudo true` is silent, the name matches), and the image's environment and `PATH` (exactly one `PATH`
entry, system folders first). Mutations (sampled): leave one
`http://` source; make the sudoers file 0644; drop `libicu76`; drop one name from `env_keep`.

Commit `feat(image): one workspace image: toolchains, sudo, apt over https through the proxy, and the package list`.

**Notes from W1's build and its review for later tasks (recorded, not fixed in W1):**
- **E1-4 or W2:** `SandboxApi.cs` (about `:123`) still runs `bash -lc`, and Debian's `/etc/profile` resets `PATH` for non-root users, dropping the
  image's `/workspace/...` entries. E1's `bash --noprofile --norc` fixes it; whichever of E1-4 and W2 lands the change owns it. W1's tests
  run commands through `bash --noprofile --norc -c`.
- **W3:** the dpkg hook rebuilds `packages.txt` from `apt-mark showmanual` after every apt run, the replay's own install included, so lines
  the agent wrote that are not installed packages (unknown names, local `.deb` names, non-names) are gone from the file after a replay. The
  list is "the manual packages", not a free-form file. `replay-packages` is exercised by hand in W1 (counts line, stamp, a second run) and tested in W3.
- **W3 (review of W1, finding 7):** `replay-packages` accepts apt regexes: a name such as `sqlit.+` passes the name pattern (it allows `.` and `+`)
  and apt expands it in both `apt-cache show` and `apt-get install`. Match exact names instead (`apt-cache pkgnames | LC_ALL=C sort -u |
  LC_ALL=C comm -12 names -`: one call instead of 500). One bad or uninstallable name fails the single batch install, and "retry until it
  succeeds" would then retry forever on every networked command: fall back to installing one name at a time when the batch fails. `installed=`
  counts names asked for, not packages installed (four already-present names print `installed=4`): count from `dpkg-query` before and after.
- **E1-6 (review of W1, finding 8):** launch the forwarder with `-I -S` as well as `-I`: in `p-` it runs as root, and `-I` still runs `site`, hence
  the purelib `.pth` files the agent can write. It imports only `selectors`, `socket` and `sys`. Defence in depth, since the agent has root through
  `sudo` anyway.
- **W2/W4 (review of W1):** after an image rebuild under the same tag, an existing container keeps running the old image until the idle reap or a
  delete removes it, because the seal compares `config.Image` by name (`SealFlags.cs`). The host step's "every container is replaced once" holds
  only because E1-6 changes the flags. This predates W1.
- **Follow-up (not built):** the mise checksum comes from the same release as the binary (trust on first use); the release also ships a GPG-signed
  `SHASUMS256.asc`: verify it when the pin moves. A cooldown on young pins (mise two days old, pnpm five when pinned) is optional.
- **W2:** a read-only bind of a host file at `/etc/hostname` worked on APPSVR2's Podman 5.7 in W1's runs (CLI `-v ...:ro`, and `Binds` through the
  compat API in `RuntimeImageTests`): the engine's own is replaced, root gets `Read-only file system`, `umount` is refused. That is an
  observation, not W2's proof: W2's row (R3) still proves it through the sandbox service's own container creation.

---

### W2 [Opus, T3]: The private profile: sudo, `KILL`, a writable root, no `no-new-privileges`, read-only `/etc` binds

**Start now: the spike's Step 0 facts are folded in** (above; its rulings R1-R9 bind this task). No network needed. Lands before or after E1-6; the second rebases
(both edit `SealFlags.cs`). If E1-6 lands first, W2 adds the private set to its profile record; if W2 lands first, it adds the
key test to today's single flag set and E1-6 turns it into the record.

**Files:**
- `src/Meshstead.Sandbox/SealFlags.cs`: for `p-` keys only: `ContainerUser = "0:0"` (new; `User = "10001:10001"` stays the exec
  user); `Hostname = "localhost"` (with W1's `hosts` file, so `sudo` does not warn; R3); the sysctl `net.ipv4.ip_unprivileged_port_start=0`
  in `HostConfig.Sysctls` **on trial** (R2: kept only if its row passes through the compat API on real Podman, else dropped and
  W5 says ports 1024 and up; if kept the seal compares it); `CapAdd` the seven; `ReadonlyRootfs = false`; `SecurityOpt` = the profile's option alone; two read-only file binds
  (`hosts`, `hostname`) from the service's profile folder, which `ProfileFile` already writes and passes to Podman.
  `Difference` compares what Podman 5.7 reports (Step 0 fact 3, **Decided, R8**): `CapAdd` empty and `CapDrop` equal to Podman's
  default set minus the seven, in the compat spelling without `CAP_` (so the effective set is the default set minus `CapDrop`),
  `SecurityOpt` exactly the seccomp entry; and `Hostname` `localhost` (below). It also requires the root writable and `no-new-privileges` absent for `p-`, and present for `r-` and `s-` (unchanged there). For every
  non-scratch key the environment gains `DOTNET_CLI_TELEMETRY_OPTOUT=1` and `DOTNET_NOLOGO=1`; the sealed set gains them too.
  **Final lists:** sealed seven variables (E1's five and the two); private and shared fourteen (E1's twelve and the two).
- `src/Meshstead.Sandbox/PodmanSandboxRunner.cs:553-558`: the killer exec (`GroupKiller`, and the plain group KILL) runs as
  `0:0`. `GroupKiller` reads `kill -0`'s `EPERM` as "the group is gone" (`:66-68`), which a 10001 killer gets for a group of root
  processes; as `0:0` with `KILL` it gets the truth (reproduced on 5.7 by the spike; Step 0 R4). The `timeout` wrapper (`:49-51`)
  keeps running as 10001. The immediate (abandon) path's `kill -KILL -- -pgid` needs both `0:0` and `KILL` too. Command execs
  stay `Tty = false` (R5).
- `src/Meshstead.Sandbox/HelperFlags.cs:89-93`: checkpoint helpers get their own list `["no-new-privileges", profile option]` and
  **their own limits** (`HelperMemoryMb = 1024`, `HelperPidsLimit = 256`, today's figures), so the raise below does not reach them.
- `src/Meshstead.Sandbox/SandboxSettings.cs`: defaults `MemoryMb` 1024 → **2048**, `Cpus` 1 → 2, `PidsLimit` 256 → 1024, `TmpfsMb`
  → 512. Operator settings, as today; the README shows the total (below).
- `README.md`: the private profile, what root can and cannot do in it, the residuals (Risk 1, and Risk 2's tmpfs fill if W2 cannot
  close it) in plain words, the memory total and
  its host step, "only `/workspace` is kept; system changes last until the container is rebuilt; prefer installs under
  `/workspace`", and that `podman volume export` backups can now hold setuid files owned by uid 0 (extract without restoring
  owners).

**The memory total.** Each container's limit is a ceiling, not a reservation; nothing caps the number of live containers (a
person with seven agents has seven `p-` workspaces). On a 28 GB host: 28 − Postgres 1 − core 2 − sandbox service 0.5 − about 4
for the system, page cache, the runtime tmpfs and other services (an assumption) ≈ **20 GB for workspaces**, which is ten
containers at a 2 GB ceiling, or five at 4 GB. **Recommended host step (owner's go; Decided, R7):**
`MemoryMax=20G` and `MemorySwapMax=0` on the sandbox account's `user@<uid>.service` (a drop-in), so an overrun is killed inside
the slice, never Postgres. The spike saw the container's cgroup at `user-1000.slice/user@1000.service/user.slice/libpod-<id>.scope`
on the login account, so the slice limit bounds all containers: **confirmed by analogy; verify with `systemctl show
user@<uid>.service -p MemoryMax` after applying it at deploy.** The runtime tmpfs is 2.9 GB on the login account, so two
containers at 2 GB can fill it through R3's residual. Admin → Sandbox shows the per-container limit and the slice's `MemoryMax` when the service can read it.

**Existing tests changed knowingly** (each named in the PR with why; the changes apply to the private set; rows for `r-`/`s-`
keep today's expectations):
- `Seal/SealTests.cs:158-175` `a_run_is_not_root_inside_or_out` → `a_command_runs_as_the_agent_with_no_capabilities_until_sudo`:
  keeps `id -u` 10001, `CapEff` zero and the uid-map pin; `CapBnd` becomes the seven and `NoNewPrivs` 0 (private key).
- `SealTests.cs:139-150` `a_run_cannot_write_outside_its_workspace`: for a private key, `/x`, `/usr/x`, `/etc/x`, `/home/x` answer
  `Permission denied` as 10001 (not `Read-only file system`); its comment ("which a run as root would get past") is now the
  design and is rewritten; a shared-key row keeps `Read-only file system`.
- `SealTests.cs:178-180` `EngineMounts`: `/run` and `/var/tmp` are tmpfs only under a read-only root; the list becomes per key.
- `SealTests.cs:264` (`ReadonlyRootfs.ShouldBeTrue`), `:265` (`CapAdd` empty), `:271` (the exact `SecurityOpt`), `:272`
  (`config.User`): per key.
- Difference rows `SealTests.cs:322` "writable root" and `:323` "a capability added" (private: the expected shape; shared: still a
  difference), `:325` "one capability kept" (it keeps `SETUID`, now one of the seven: use `NET_RAW`), `:326` "no
  no-new-privileges" becomes **"no-new-privileges present"** for a private key, `:328-332` (the seccomp rows) without the
  `no-new-privileges` entry for a private key, `:333` "root user" (the expected container user for a private key). New rows:
  "an eighth capability (`NET_ADMIN`)", "a missing capability (`KILL`)", "the container user 10001 for a private key",
  "the `/etc/hosts` bind read-write", "the `/etc/hostname` bind read-write", "a hostname other than `localhost`"; and the capability
  rows read the compat spelling (`CapAdd` `[]`, `CapDrop` without `CAP_`).
- `Seal/ProfileTests.cs:121`, `:208`, `:360` (exact `SecurityOpt`): per key. `:345-347` (mount refused) stays.
- `Seal/LifecycleTests.cs:221` "writable root" and `:222` "user 0": the matching shape for a private key; `:228-238` (containers
  made by hand with older options): rebuilt per key, plus one private row with `no-new-privileges` (replaced).
- `Seal/ProfileWorkloadTests.cs:88`, `:246-255`: the workload shapes become the private set; the "D1 install exec" shape is deleted.
- **Unchanged:** `Seal/CheckpointTests.cs:598` (helpers keep `no-new-privileges`); `Seal/ComposeSealTests.cs:195-200`
  `the_sandbox_cannot_gain_privileges` (the sandbox *service's* own compose container keeps `no-new-privileges:true`).
- **E1-6's rows that change with this task:** "eleven or thirteen variables" → "thirteen or fifteen"; "a third security option"
  stays for `r-`/`s-` and becomes "a second security option" for `p-`; "exactly two mounts" becomes "exactly the five" for `p-` (the volume, the egress folder, `hosts`, `hostname`, `.containerenv`).

**New rows** (full proofs):
- **(S)** `sudo_gives_root_inside_and_nothing_outside_the_seven` (`sudo id -u` = 0; under sudo `CapEff` = the seven exactly).
- **(S)** `what_root_still_cannot_do` (one theory; each row with its control). Rows: `unshare -U` (control: none, the profile
  refuses for every uid); `mount -t tmpfs` (control: a hand-made container under `seccomp=unconfined` mounts, so the profile is
  what refuses); `ip link add` (refused); a raw `connect()` to 1.1.1.1:443 with every proxy variable unset (`ENETUNREACH`; only
  `lo`); write `/run/meshstead` (`EROFS`, after E1-6); write `memory.max` and `pids.max` (refused; control: the files are
  owned by container root, so the read-only mount is what refuses); append to `/etc/hosts` (`EROFS`; control: a container made
  without the binds lets root write it; the spike showed the `hosts` bind holds, `umount` and remount refused); append to
  `/etc/hostname` (`EROFS`, same control; **proved by W2**, R3) and `/run/.containerenv` (the same, added by W2's review); `/proc/1/root`
  shows only the container's own root (not built: see W2's as-built notes).
- **(S)** `a_timed_out_sudo_command_and_its_root_children_are_ended` (`sudo sh -c 'sleep 600 & sleep 600'` with a 2 s budget:
  nothing of it left afterwards). Mutation: the killer as 10001 → red.
- **(S)** `an_abandoned_command_with_agent_and_root_members_is_ended` (R4: the immediate path, a group holding a 10001 member and a
  root member, abandoned before the budget). Mutations: the killer as 10001 → the root members survive, red; without `KILL` → the
  10001 member survives, red. **Both rows assert that every process is gone (a process list), never `kill`'s exit code**, which is
  0 when only part of the group was signalled.
- `a_command_exec_runs_without_a_tty_and_sudo_stays_in_the_commands_group` (R5: `Tty = false` pinned on the exec; under `sudo` the
  process shares the wrapper's process group). Mutation: `Tty = true` → red.
- **(S)** `sudo_does_not_warn_about_the_host_name_and_the_hostname_bind_is_read_only` (R3: `sudo true` prints nothing on stderr; the
  hostname is `localhost`).
- `a_dev_server_can_listen_below_1024` (R2: `Sysctls` through the compat API on real Podman; a bind to port 80 as 10001. Passes → the
  sysctl stays; fails → delete the sysctl and this row, and W5 says ports 1024 and up).
- **(S)** `a_shared_or_scratch_workspace_has_no_sudo` (an `r-` and an `s-` key: `sudo -n true` fails, `CapBnd` zero).
- `apt_and_dpkg_run_under_sudo_in_a_writable_root` (a local `.deb` the test builds, `sudo dpkg -i`; no network needed).

**Mutations (S):** keep `no-new-privileges` on `p-` → `sudo_gives_root…` red; add `NET_ADMIN` → the interface row red; drop
`KILL` or run the killer as 10001 → the timed-out and abandoned rows red; compare `CapAdd` literally → the container is replaced on every command
(the existing two-consecutive-commands row) red; drop the profile option → the mount row red; drop the `/etc` binds → the hosts row
red; give `r-` the private set → `a_shared_or_scratch…` red; run commands without `User` → `a_command_runs_as_the_agent…` red; drop the `hostname` bind or `Hostname` → the hostname row red.

Commit `feat(sandbox): a person's own workspace runs the agent with passwordless sudo; shared and scratch workspaces unchanged`.

**As built (W2, before E1-6):**
- `enum SealProfile { Sealed, Shared, Private }` and `SealFlags.ProfileOf(key)` exist now (E1-6 adds its mount, variables and
  command to the shared and private sets). The environment is **six** variables for every profile (today's four and the two
  telemetry ones); the plan's sealed seven and private and shared fourteen arrive with E1-6's `PYTHONNOUSERSITE` and proxy
  variables. A private container has **four** mounts (the volume, `hosts`, `hostname`, `.containerenv`); **E1-6's egress folder
  makes five**: E1-6 must restate every pinned mount count for `p-` as five (`the_container_is_created_with_the_seal_flags`, its
  own `exactly ... mounts` rows).
- `SecurityOpt` is compared **exactly** for every profile (no-new-privileges spellings read as one): the private set is the
  profile alone, the others no-new-privileges and the profile. E1-6's "exactly two options" rule for `r-`/`s-` is therefore in.
- The seal compares the **effective** capability set (Podman's default set less `CapDrop`, plus `CapAdd`, either spelling) with
  the profile's exactly: the seven for `p-`, none otherwise. The row "one capability kept" uses `SYS_CHROOT`, not `NET_RAW`:
  `NET_RAW` is not in Podman's default set, so it is never in `CapDrop` and dropping it there changes nothing.
- The three fixed files are written by `ProfileFile` beside the seccomp profile, named by their hash (`etc-hosts-<hash>`,
  `etc-hostname-<hash>`, `run-containerenv-<hash>`, the last empty), mode 0644 (the agent reads them; inside they are container
  root's), rewritten when missing. A create with a missing bind source makes Podman leave an empty folder at that path: the
  write removes an empty folder there first, and refuses (the create fails, saying why) when the folder holds anything.
- Killers: `SealFlags.KillerUser(key)` is `0:0` for `p-` only; `r-`/`s-` keep 10001 (their containers hold no capability, so
  root there could not signal 10001's processes). Every exec sets `TTY = false`.
- `SandboxApi` runs `bash --noprofile --norc -c` (W1's note): one line, taken here; E1-6's planted-profile (S) row stays E1-6's.
- Not built here: the `/run/meshstead` row (needs E1-6's mount); the `/proc/1/root` row (it could not fail on a real mount
  leak; `nothing_of_the_host_or_the_core_is_mounted` now runs for a `p-` key instead). The D1 install shape in
  `ProfileWorkloadTests` is deleted; its apt row runs `sudo apt-get` in the private shape, and its dotnet row uses the runtime
  image's own SDK (no separate SDK image).
- Unchanged by W2 and still W4's: after an image rebuild under the same tag a container keeps the old image until it is removed.

---

### E1-6 [Opus, T3]: The workspace profile's mount and the forwarder (as E1 Task 6, with the key-based sets)

As E1 Task 6, after E1-4, E1-5 and W2 (or before W2; see W2), with the three sets above: `SealProfile { Sealed, Shared, Private }`
chosen by the key. Every (S) row of E1 Task 6 stays, with W2's three row changes. **Deploy:** the runtime image rebuilt as the
sandbox user first (README step), W1's image included; every container is replaced once at its next use.

**Pending, BINDING (from E1-4's deep review, `.superpowers/sdd/ow-e1-4/review-1.md` finding 8; coordinator, 2026-11-18):**
- **The key folder is mounted READ-ONLY, and the seal compares that exactly** (`RW false`, the exact source `EgressSockets.HostFolder(key)`,
  the destination `/run/meshstead`). In rootless Podman container root is the sandbox user on the host and owns its key folder: through a
  writable mount it could swap `egress.sock` for a link between the service's `Bind` and its `SetMode`, and the service would then make any
  file the sandbox user owns 0666. The read-only mount is the only thing that stops it.
- **The service's start sweep deletes whole key folders.** That is safe only while every container is removed when the service starts (the
  runner does so today). If W4 or later work keeps containers across a service restart, the sweep must delete only the `egress.sock` inside
  each key folder and keep the folder, or the surviving container keeps a bind to a deleted folder and loses its socket for good.
- **The Admin -> Sandbox host-address warning** (E1 Task 4's `AdminSandboxTests.the_sandbox_view_warns_when_the_host_addresses_are_unset`, its
  own card) **must land before E1-6 deploys**: from then on a workspace on a host with a public address can reach that address through the
  guard while `MESHSTEAD_HOST_ADDRESSES` is unset.

**As built (E1-6):**
- **Shared (`r-`) gets the mount, the proxy variables and the forwarder too** (the Architecture's three sets: "the egress folder mount, network
  decided by the room"); only `s-` has none, and the seal refuses the mount, the forwarder and any proxy variable on an `s-` key. Mounts: `s-`
  one, `r-` two, `p-` five. Environment: `s-` seven (W2's six and `PYTHONNOUSERSITE=1`), `r-` and `p-` fourteen (and the seven proxy
  variables). Command: `s-` `tail -f /dev/null`; `r-`/`p-` `meshstead-egress -I -S /usr/local/libexec/meshstead/egress.py`.
- **The key folder is bound read-only and compared exactly** (both the engine's `Mounts` report and `HostConfig.Binds`): rows for another key's
  folder, the whole egress folder, a folder inside its own, the Podman folder, read-write (each report alone), another destination, none. The
  behaviour row is `PrivateProfileTests.what_root_still_cannot_do("its network socket")` (root's `rm` + `ln -s` get `EROFS`; control: the same
  container with the bind read-write lets root swap the socket).
- **The sweep:** kept as E1-4 built it (whole key folders), and made safe by a use-time check instead of relying on the start's removal: a
  container is never used while this process holds no socket for its key (`EgressSockets.IsListening`); it is replaced, so a container that
  outlived a start (its removal failed) never runs with a bind to a deleted folder. Row:
  `LifecycleTests.a_container_that_outlived_the_services_start_is_replaced_not_used_without_its_socket`.
- **Socket lifecycle:** `EnsureAsync` before every create (Podman 5.7 would otherwise make the missing folder itself, 0755, at create: so
  ensure-after-create is not observable, and only "no ensure" is; the order row is kept for an engine that refuses a missing source, and
  is not a floor: on Podman the order guards no identity); `CloseAsync` only after the container is confirmed gone, on the idle reap
  (under the key's lock) and on a workspace's delete (inside the preempt, while new commands are held out). The lock and the hold keep
  the close tidy; the use-time check is what keeps it safe (a container made beside a closed socket answers 503 and is replaced). Not on the start's orphan reap:
  the sweep has already deleted every key's folder. Not on stop, restore or a replacement: the workspace goes on, and the next create reuses
  the socket.
- `/status` warns (Copy) when the configured image lacks `meshstead.egress-forwarder=1`.
- **One egress folder per install** (review 1, finding 3, ruled by the coordinator): the folder is not scoped by `Sandbox:Prefix`, so a
  second install given it would sweep this one's sockets and, for a key both hold, replace this one's socket with its own. Documented in
  the README host step and on `SandboxSettings.EgressDirectory`; no code.

**Notes for later tasks (from E1-6):**
- **W4 (BINDING, from E1-6's review):** keeping private containers across a service restart now meets the whole-folder sweep and the
  use-time check (`EnsureLockedAsync` replaces any container whose key has no socket of this process; keep it as the fail-safe). W4 must:
  - make the start sweep delete only each folder's `egress.sock` (`EgressSockets.StartAsync`), not the whole folder;
  - not close the socket of a private container the idle reap **stops** (the close in `ReapIdleAsync` is for a removal);
  - make the socket before **starting** a stopped container, not only before a create: Podman re-resolves the bind path at every start
    and makes a missing folder itself, so a container started after its folder went comes up with an empty folder and a 503;
  - make the socket of every container the start keeps, or each is replaced at its first use;
  - settle the one-folder-per-install question (finding 3: prefix in the path, or a refusal) before it keeps containers across restarts.
  Row for W4: a stopped `p-` container started on the next command reaches the service (`NetworkProbe`'s 502), its id unchanged.
- **W5:** E1-6 rewrote one README sentence ("There is no network inside a workspace yet"), which had become false; W5 owns the final text of
  "The workspace".
- **W6:** a fresh container's first command may race the forwarder's bind of `127.0.0.1:3128` (no readiness wait; in practice the exec's own
  start is slower than the forwarder's). If the pip row ever sees `Connection refused` on 3128, add a readiness wait in the product
  (`EnsureLockedAsync`: a probe of 3128, not of the socket's folder), never a retry in the test. `NO_PROXY` has no `::1`: a dev server
  reached as `[::1]` goes to the proxy and is refused; W6's `localhost:8000` row works (curl falls back to 127.0.0.1), and its comment must say so. E1-6's rows reach the service through a dead core: a `502 Bad Gateway` first line means forwarder, socket and service all
  answered (`LifecycleTests.NetworkProbe`).

**Follow-up card (not built in W5):** a scheduled check's script runs with no network, and no agent runs workspace tools in that workspace, so the
prompt says nothing about it; the sentence belongs in `job_manage`'s `script` schema description ("... whose printed output is what is checked. It runs
with no network.").

**Known (for the rooms-network follow-up, `feat/rooms-network`; harmless while the core refuses every `r-` connection):**
- A shared room's `HOME` (`/workspace`) is every member's: one member can steer another's tools through `.npmrc`, `.curlrc`, `pip.conf` or
  `.gitconfig` (a proxy, `insecure`, an index, hooks); `PYTHONNOUSERSITE=1` closes only Python's user site. Give each command its own `HOME`,
  or accept it and say so.
- In a shared room the forwarder is 10001's, like every member's commands: any member can `kill -STOP` it (the room's network hangs) or kill
  it (the container ends). No member can read or steer another's traffic through it. An option: run it under its own uid in `r-`.

---

### E1-7 [Opus]: A command's window, its Network line, and the private-chat card rule (as E1 Task 7, with one cut, one addition)

As E1 Task 7, after E1-3a.
- **Cut 4:** commands do **not** set `ToolResult.FromOutside` in milestone 1. The cost, recorded: a page fetched with `curl`
  can drive a skill or job save with no card where `web_fetch` cannot, and a skill saved that way can be used in a shared room
  later. E1's Risk 3 names the mark as its mitigation and is edited. **Rooms-network ruling:** shared rooms' commands have network
  too, and the cut stands there as well (the owner dropped the "for this reply" card; E1 Task 13, which was to bring the signal
  back, is deleted). So in a shared room a page fetched by a command does not mark the reply either. Deleted:
  `an_allowed_connection_reaches_the_stored_step_as_outside`, `a_turn_that_curled_a_page_gets_the_skill_save_gate`,
  `a_turn_whose_command_reached_the_internet_cannot_save_a_job`.
- **Addition (review "Q2"):** `CommandRun.Need` skips the `pipe-to-shell` danger when the workspace's scope is a person (three
  lines). The rule does not match `| sudo sh`, `bash <(curl …)` or `sh -c "$(curl …)"`, and `npm install` runs lifecycle scripts
  from the network uncarded, so in a person's own workspace it stops nothing. **Rooms-network ruling:** in a room's workspace,
  with no sudo, the pipe can only touch the shared volume, which `npm install`'s own scripts reach uncarded too; the rule asked
  nowhere else, so it is deleted with its spec, and the skip with it (branch `feat/rooms-network-pipe-deletion`; it was a hardline rule of approval modes §3 item 4, deleted on the
  owner's ruling of 2026-11-18).
- **Kept:** the window opens and closes however the command ends (S), the Network line right after the exit line, before the undo note and the output (S; revised from "always last" by the E1-7 review, F1), `python3 -P`.

---

### E1-8 [Opus]: The org switch, default on (as E1 Task 8, inverted)

As E1 Task 8 revision 3, after E1-3a, with the default inverted (owner, 2026-11-18): `Organization.WorkspaceNetworkOff` (false =
on), so every org, new or stored before the field, is on. `PUT /api/admin/workspace-network {on}` by an admin writes
`WorkspaceNetworkOn` / `WorkspaceNetworkOff` audit rows; off cascades `WorkspaceNetworkTurnedOff` on the `egress` queue and cuts
every open relay. The default leaves no audit row (said in the README).

**Tests:** Bobcat specs: `an_org_has_workspace_network_until_an_admin_turns_it_off` (an org stored before the field included);
**(S)** `turning_workspace_network_off_cuts_every_open_relay_and_refuses_the_next_connection`; **(S)**
`a_member_cannot_turn_workspace_network_off_or_on`; `turning_it_on_or_off_leaves_one_audit_row_naming_the_admin_and_setting_it_to_what_it_is_leaves_none`.
Facts: `the_cut_message_goes_to_the_egress_queue`; `AdminSandboxTests.the_sandbox_view_says_whether_network_is_on`. From E1 Task 8's
eight, deleted: `two_admins_turning_it_on_at_once_leave_one_row` (behaviour on `Organization`'s existing concurrency) and
`an_org_stored_before_the_field_reads_as_off` (inverted into the first spec); `setting_it_to_what_it_is_leaves_no_row` is merged
into the audit spec. The route tables gain one route relative to the branch's base. Mutations: don't cascade → the cut spec red;
read an unset field as off → the first spec red.

**Sequence (single-owner install):** E1-8 may follow the first deploy by a day (network is on by default without it, and stopping
the sandbox service is the operator's kill switch meanwhile). It is required before a public release.

### E1-9 [Sonnet]: The switch on Admin → Sandbox

As E1 Task 9, plain: "Workspace network: On (the default)", or "On since {date}, by {name}", or "Off since {date}, by {name}"; one
button; no acknowledgement checkbox, no passkey. Tests: four (`shows_on_by_default`, `names_who_and_when`, `turning_off_sends_off`,
`turning_on_sends_on`), from E1's six. Off the critical path.

---

### W3 [Opus] (first to cut): The package list is replayed in a new container's first command with network

After W1 and W2; useful only with E1-6 and E1-7.

**Behaviour:**
- The core sets `RunRequest.Network = true` when the command's window opened with the policy on (the org switch). Nothing
  else ever replays: file tools, zips, exports, fingerprints, `r-` and `s-` workspaces (no sudo, no list to replay) and a switched-off
  org create containers without it.
- When a run has `Network` and the private container has no stamp `/var/lib/meshstead/replayed` and a non-empty list, the
  sandbox runs, before the command, one exec **as `10001:10001`**: `sudo -n /usr/local/libexec/meshstead/replay-packages`, bounded
  to 180 s or what is left of the request. Until a replay succeeds, every later command with network tries again; a container
  whose stamp exists never replays.
- `RunResult.Replay`: counts only (installed, skipped, unknown), seconds, ok. Never the text of a line.
- `CommandRun.Describe` adds one line before the undo note (Copy).

**Files:** `src/Meshstead.Sandbox/PodmanSandboxRunner.cs` (the run path); `src/Meshstead.SandboxProtocol/SandboxContracts.cs`
(`RunRequest.Network`, `RunResult.Replay`; the first contract change here takes the next free `SandboxProtocol.Current` after undo
M1's 3); `src/Meshstead.Tools/Sandbox/CommandRun.cs`. Test: Sandbox `Seal/PackageReplayTests.cs` (a derived test image with a `file:`
apt source holding one `.deb`: no server, no TLS); Core `CommandRunTests` (the line).

**Rows:** `a_new_container_reinstalls_the_list_in_its_first_command_with_network`; `without_network_the_replay_waits_for_a_command_that_has_it`
(a run without `Network`, then one with it); `unknown_names_and_non_names_are_counted_and_skipped_and_the_rest_installs` (a local
`.deb`'s name, `-o APT::X=y`); `a_failed_replay_is_said_and_the_command_still_runs`; the Core line. Mutations (sampled): replay
without `Network` → the second row red; replay as `0:0` → a source scan row (`PodmanSandboxRunner` has two `0:0` execs, the
killers) red; print a skipped line into the result → the third row red.

Not a floor: the list is the agent's and the replay runs at the agent's own privilege. **If cut:** a new private container lacks its
packages until the agent runs `sudo apt install` again; the prompt says how to read the list.

---

### W4 [Opus, T3: concurrency]: The idle reap stops private containers instead of removing them

After E1-6 (it edits the reaper E1-6 touches). **Not cut:** without it everything outside `/workspace` but apt-by-name vanishes five
idle minutes after the last command, every new container waits on a replay, and a background dev server ends at five minutes.
**If it slips,** the deploy raises `Sandbox:IdleSeconds` (an existing operator setting, no code) instead.

**Behaviour:** for `p-` keys the idle reap **stops** the container; `EnsureLockedAsync` **starts** a stopped container whose seal
matches and replaces one that does not; the start-up orphan pass stops private containers and removes helpers and other keys'
containers; delete, restore (`PreemptAsync`) and a seal mismatch still remove. `r-` and `s-` keys are removed as today. The egress
socket of a stopped container stays. A stopped container holds no memory, and its `/etc/hosts` is the read-only bind, so nothing
of it sits in the runtime tmpfs (and `/etc/hostname` likewise: W2 proved its bind, Step 0 R3). Stopping also ends any root `setsid` child that escaped a group kill (R4).

**Rows:** **(S)** `a_stopped_private_container_keeps_what_root_installed_and_starts_on_the_next_command`; **(S)**
`a_stopped_container_that_differs_from_the_seal_is_replaced_not_started`; `the_service_start_stops_private_workspaces_and_removes_the_rest`;
`a_restore_still_removes_the_container`. Mutations: start a mismatching container → its row red; remove on idle → the first row red.

Commit `feat(sandbox): an idle private workspace is stopped, not removed, so what was installed stays`.

---

### W5 [Pi candidate; Opus review]: The prompt and the README (E1 Task 10 folded in)

**Files:** `src/Meshstead.Agent/Turns/PlatformPrompt.cs` (the workspace block, Copy: one text true for private and shared
workspaces); `tests/Meshstead.Core.Tests/PlatformPromptTests.cs` (the one pin, replacing E1 Task 10's); `README.md` ("The
workspace": network, sudo where it applies, toolchains, the list, what persists, the idle period, the 180 s default command time
and the agent's `CommandSeconds` up to 630 s for a first `dotnet restore` or a large `apt install`). The prompt says `pip install` and
`npm install -g` work as typed (the image's config files, R6; pip only for packages without data files, so Jupyter's need a venv under
`/workspace` or `sudo pip install`), that a venv is still the better habit for a project, and, only if
W2's sysctl trial fails (R2), that dev servers use ports 1024 and up. One cache miss. Deploys with E1-7.
**Rooms-network (for W5's next round):** the block and the README must also say that a shared room's workspace has the internet
through the same proxy, under the same admin switch, with no sudo and a read-only system; and what installs there (proved on
APPSVR2's Podman, `RoomWorkspaceInstallTests` and the rooms-network report): a venv under `/workspace` with its `pip install`, a
project's `npm install` into its `node_modules`, and `npm install -g` (its prefix is under `/workspace`) work; a plain
`pip install` fails (read-only system), and `pip install --user` exits 0 but what it installs cannot be imported
(`PYTHONNOUSERSITE=1`), so in a shared room the prompt says to use a venv.

---

### W6 [Opus]: The milestone test (E1 Task 11a, narrowed)

After E1-3, E1-6, E1-7 and W2. Changes no production code. **File:** `tests/Meshstead.Web.Tests/Seal/WorkspaceEndToEndTests.cs`
(E1 Task 11a's setup: `RealSandbox`, the real `EgressListener`, a fake policy source, the strict resolver, loopback HTTPS upstreams
under a test CA).
A command's window is the real gate's: `CommandRun` takes `EgressWindows` directly (E1-7 deleted its temporary window seam once E1-3
landed), so the end-to-end host needs no extra registration for commands to open and close real windows.

**Rows (two; the shared-room row is replaced, rooms-network):**
- **(S)** `a_private_workspace_can_pip_install_through_the_guard`. Control: the switch off → refused, and the line says why.
- (rooms-network: replaced) a shared room's reach is pinned by `SharedRoomNetworkSpecs` (the room's own workspace and a
  person's workspace serving a one-person room, under the org switch); W6 needs no shared-room row.
- `a_dev_server_started_in_one_command_answers_in_the_next` (`python3 -m http.server 8000 &`, then `curl -s localhost:8000`;
  `NO_PROXY` keeps it local).

**Deleted from E1 Task 11a** (each proved elsewhere): the internal-targets row (E1-3's table and W2's proxy-unset row), the token row
(E1-4's (S) row and `a_run_inherits_nothing_from_the_service`), `curl_to_a_plain_http_address_is_refused_with_the_reason` (E1-3's
`HttpNotOpen` row), `a_raw_socket_still_gets_enetunreach` (W2's theory), `a_planted_struct_py_does_not_shadow_in_execute_code` (E1-7
pins the `-P` argv; the behaviour is Python's). No apt row and no loopback Debian archive (L1 proves apt).

Mutations: leave the forwarder out → the pip row red; read the policy on → the control red.

---

### L1 [Opus, live, owner go]: The live smoke and the H5 load check, on a throwaway stack

After W6. E1 Task 16 plus the H5 load half, on a **throwaway stack** (its own prefix, ports and sandbox store; never the running
install), gated by `MESHSTEAD_TEST_NETWORK=1`. Script and report in the PR:
- `git clone --depth 1 https://github.com/…`; `npm install express@4.21.2`; `pnpm install` in a small project; `uv pip install
  requests`; `dotnet new console && dotnet restore && dotnet build`; `sudo apt update && sudo apt install -y ffmpeg`, then
  `ffmpeg -version`; `sudo pkill -f sleep` on a 10001 process; `npm run dev &` in a Vite template, then `curl localhost:5173` in the
  next command; a container removed, then the first command with network replays `ffmpeg` (if W3 shipped). Each: time, exit code,
  the Network line.
- **H5:** a 1 GB download through the relay, and 500 parallel connections across eight workspaces: the core's and the sandbox
  service's memory and CPU, and a chat's reply latency. If either does not hold, the caps are lowered before the deploy goes live.
- On a single-owner install L1's H5 half may follow the first deploy by a day; it is required before a public release.

---

## E1 tasks: needed, cut, deferred

| E1 task | Milestone 1 | Note |
|---|---|---|
| 1 Connector floor | **merged** (#101) | Compose settings pulled forward as C0 |
| 2 Step-up | deleted (E1 rev 3) | |
| 3 Core gate | **needed**, split 3a (interfaces) + 3 | Cut: per-command byte ceilings |
| 4 Sockets, parser, compose, host step | **needed**, as planned | Both attempt caps kept |
| 5 Forwarder | **needed** | Built; rebase and the security review redone |
| 6 Workspace profile and seal | **needed** | Three sets by key (W2) |
| 7 Windows and Network line | **needed** | Cut: `FromOutside` from commands; added: the private-chat pipe-to-shell rule (the rule is deleted by `feat/rooms-network-pipe-deletion`, on the owner's ruling of 2026-11-18) |
| 8 Org switch | **needed**, inverted | Default on; plain on/off; audit rows; may follow the first deploy by a day |
| 9 Admin card | wanted, off the critical path | |
| 10 Prompt head | folded into W5 | |
| 11a Milestone test | folded into W6 (three rows) | |
| 12 Plain HTTP, ports | **deferred** | apt moved to https (W1) |
| 13 Room switch | **deleted** (rooms-network) | Shared rooms have network under the org switch, and keep today's flags (no sudo) |
| 14 Footer | **deferred** | The model has the Network line |
| 15 Invisible characters | **deferred** | |
| 16 Real registries | folded into L1 | |

## Undo M1 and milestone 1

- **No undo M1 task is a prerequisite.** Task 4's floor was E1's condition "until H6 or the floor"; H6 is done.
- **Shared files with undo M1** (whoever lands second rebases): `SandboxContracts.cs` (undo 1, 4; W3), `PodmanSandboxRunner.cs` (undo
  1, 4; E1-4, E1-6, W2, W3), `CommandRun.cs` (undo 1, 4, 7; E1-7, W3), `WorkspaceContainers.cs` (E1-6, W4). Undo M1 owns protocol 3.
- **How undo plays:** an undo point is a snapshot of `/workspace` by a root helper, so files `sudo` made there are kept and put back
  with their owners. A restore removes the container (W4 keeps that), so an undo of one turn also discards **every** change root made
  outside `/workspace` since the container was made, from earlier turns too, not only that turn's; the list, being in `/workspace`,
  comes back as it was and is replayed (W3). The README and the prompt say: only `/workspace` is kept. This changes what the undo
  spec says an undo does (contradiction 14).

## The volume and ownership story

Unchanged: the volume is owned by 10001 and every command runs as 10001, so files land as 10001. Files made with `sudo` inside
`/workspace` are owned by container root (on the host, the sandbox account). The checkpoint helper (root) keeps and restores them;
`podman volume export` reads everything. The zip and the export run as 10001 and leave out what 10001 cannot read; the fingerprint
fails whole on an unreadable folder (`Fingerprints.cs:25`), so a redo asks first (the safe direction). The README and the prompt say
`sudo chown -R agent /workspace` fixes it (that command meets the `recursive-permissions` card, which offers "always" in a person's
own workspace). The dpkg hook leaves `.meshstead` and its list as 10001.

## Host steps

| Step | Who |
|---|---|
| The host's address as `MESHSTEAD_HOST_ADDRESSES` in the live `.env` (C0) | Covered by the owner's deploy go |
| The egress folder (sandbox user, 0700, persistent) and `MESHSTEAD_EGRESS_TOKEN`, `MESHSTEAD_EGRESS_DIR` (E1-4) | Covered by the owner's deploy go |
| Rebuild the runtime image as the sandbox user (W1, before E1-6's deploy): about 1.6 GB, inside the H6 store | Deploy routine |
| `MemoryMax=20G`, `MemorySwapMax=0` on the sandbox account's `user@<uid>.service` (W2's total) | **Owner go** (recommended; confirmed by analogy to the login account; verify with `systemctl show user@<uid>.service -p MemoryMax` after applying, R7) |
| L1: a throwaway stack with internet, and its H5 half | **Owner go** |
| H6 | Done (2026-11-17) |
| Nothing else: no H2, H3, quota helper, nomap | |

## Lanes, dependency graph and critical path (four streams)

```
Stream 1:  E1-3a ──► E1-3 ─────────────────────────────┐
              │                                         ▼
Stream 2:  E1-5, C0 ──► E1-4 ──► E1-6 ───────────────► W6 ──► deploy ──► L1
              │          ▲          ▲   ▲               ▲
              └──────────┘          │   │               │
Stream 3:  W1 ──► [spike facts] ──► W2 ─┘ ──► W4 (after E1-6)
Stream 4:  E1-7 (after E1-3a) ──────────────────────────┘ ──► E1-8 ──► E1-9 ──► W5 ──► W3 (first to cut)
```

- **Critical path:** E1-3a → E1-4 → E1-6 → W6 → deploy. E1-6 also waits for E1-5 and W2; W6 also waits for E1-3 (the gate's body)
  and E1-7. Without the E1-3a lever the path is E1-3 → E1-4 → E1-6 → W6 → deploy.
- **Start today:** E1-3a then E1-3 (stream 1); E1-5's rebase and review and C0 (stream 2); W1 (stream 3); E1-7 as soon as E1-3a merges
  (stream 4).

## Dates (build and review time only)

| Task | Days (build + Opus review + one fix) |
|---|---|
| C0 | 0.25 |
| E1-5 rebase + review | 0.5 |
| E1-3a | 0.25 |
| E1-3 | 1.5 (T3) |
| W1 | 0.5 |
| W2 | 1 (T3) |
| E1-4 | 1 (T3) |
| E1-7 | 1 |
| E1-6 | 1 (T3) |
| E1-8, E1-9 | 1 |
| W3, W4 | 0.75 each |
| W5 | 0.25 |
| W6 | 0.5 |
| Deploy, image rebuild, L1 | 0.5 |

- **The table's own sum on the path without the lever** is E1-3 1.5 + E1-4 1 + E1-6 1 + W6 0.5 + deploy 0.5 = **4.5 days** from the
  morning of 11-19: **2026-11-23**, every task in one round. Revision 1 said 11-22; that was wrong.
- **Earliest: 2026-11-23. Realistic: 2026-11-25 to 11-26** (half a day extra on each of the three T3 tasks on the path, the rate
  seen on 11-17 and 11-18; plus the first 1.6 GB image build in each test context and on the host, the throwaway stack for L1, and
  the owner's go at three points). **2026-11-28** if E1-3 takes a third round or a go waits over the 11-26 holiday.
- **The lever:** E1-3a (the interfaces, a few hours) lets E1-4, E1-7 and E1-8 run beside E1-3: about a day off the path, so realistic
  becomes **2026-11-24 to 11-25**.

## Decided in this plan (defaults; the owner can override)

1. **Container user `0:0`, commands as 10001** for private keys. The agent holds no capability until `sudo`; DP0 showed that a 10001
   container with added capabilities would give them to every agent process instead.
2. **Capabilities follow the key**: `p-` private; `r-` and `s-` today's flags (the coordinator's "Q3" ruling). Network does not
   follow the key: the org switch governs `p-` and `r-` (rooms-network).
3. **apt over https** through an apt proxy file in the image: E1 Task 12 is not needed.
4. **Byte ceilings cut; both attempt caps kept.**
5. **No outside-content signal from commands** (Cut 4), in shared rooms too now that they have network (rooms-network).
6. **`pipe-to-shell` is deleted** (rooms-network; it had asked only in shared rooms; a hardline rule, deleted on the owner's ruling of 2026-11-18). The other nine terminal rules are unchanged
   in this milestone (the review's table marks five as candidates to loosen later, with L1's transcript in hand).
7. **`KILL` is the seventh capability**; the killers run as `0:0` (the spike reproduced the hole on 5.7: a killer needs both).
8. **The engine's writable `/etc` files are replaced by read-only binds** of fixed files the service writes. The spike proved the
   `hosts` bind (the engine leaves the path alone; root gets `EROFS`); W2 proved `hostname`; there is no `resolv.conf` bind (it is not
   an engine bind with `--network none`; deleted). `Hostname` is `localhost`.
9. **Limits:** 2 GB, 2 CPUs, 1024 pids, 512 MB `/tmp` per private or shared container (operator settings); helpers keep 1 GB and 256.
10. **Idle stop instead of removal** for private keys (W4); if it slips, a longer `IdleSeconds`.
11. **The replay reads names only, runs as 10001 through `sudo -n`, only in a command with network, retries until it succeeds,
    and reports counts.** First to cut.
12. **Telemetry off by default** (`DOTNET_CLI_TELEMETRY_OPTOUT`).
13. **The spike's rulings R1-R9** (Step 0 facts, above): `env_keep` in the sudoers file, the port sysctl on trial, the hostname bind to
    prove, both kill paths and `Tty = false` pinned, pip and npm settings as config files, 2 GB kept with the slice step to verify,
    runc 1.4.0, the spike's limits stated. **The `resolv.conf` bind is deleted** (coordinator ruling, 2026-11-18, from the spike), and
    the pip and npm config-file route (R6) is accepted by the coordinator, amended by the W1 probes (npm's file is `/usr/local/etc/npmrc`; pip needs the
    agent-owned system folders because of `PYTHONNOUSERSITE=1`; the image `PATH` has the system folders first); `p-` has exactly five mounts once E1-6 lands (four before it: the volume and the three fixed files).
14. **A live tunnel is not cut when a narrower command opens in the same workspace** (Decided, coordinator, 2026-11-18, from the E1-3
    deep review's (3a)). A `p-` workspace serving a shared-room command (an audience of one) while a private chat's tunnel is open keeps
    that tunnel; only new connections are refused (the AND of the windows). Never closed in milestone 1: the workspace's files already
    carry data between a person's chats, so a cut would buy nothing over that channel, would kill the owner's own download, and would need
    new copy. What is closed: a tunnel never outlives the commands it was decided under (E1-3, review finding 1). Rooms-network: a
    shared-room command is no longer narrower (both are on under the org switch), so only an org switched off or a room gone narrows a
    window now.
15. **The held secrets are read once per command window, with the policy** (Decided, coordinator, 2026-11-18, from the E1-3 deep review's
    (3b)). A refusal then costs no database read. A secret saved while a command runs is checked from the next window opened anywhere; the
    residue is at most one log line and one Network line for that command, and a command that already holds the secret could send it in a
    TLS body anyway. A fresh read per allowed connection is not added.

## Release checklist (not milestone 1; each must be true before a public release)

- **Container root is not the sandbox account.** Plain `--userns=nomap` shifts every existing id by one; under it a nomap helper
  cannot write the existing checkpoint store, and the image may be copied per mapping (recon C6.2, review CR2), none of it
  probed. A candidate that avoids the shift is an explicit map sending only container uid 0 to a spare sub-id. It is a plan of its
  own with probes and a migration (the reviewer's guess: one to two weeks with T3).
- Network reads as off, with a sentence on the Network line, while `MESHSTEAD_HOST_ADDRESSES` is unset (a host with a public
  address is otherwise reachable on that address through the guard).
- E1-8 and L1's H5 half done; the README's rationale paragraph for passwordless sudo with `no-new-privileges` off.
- A per-workspace disk quota (the multi-team tier's helper), since one workspace can fill the H6 store for everyone.
- (Removed: the runtime tmpfs fill through `/etc/hosts`, `/etc/hostname` and `/run/.containerenv`. W2 closed all three with
  read-only binds and pins that no other read-write bind exists, Step 0 R3.)

## What can be deleted

From the earlier plans, before they are built:
- The D1 plan whole (PR #94 closed).
- The dev profile, dev image, "Turn on dev", `control.sock` in this milestone, the shims (sudo is real), the runtime self-check, the
  10001-writable-directory image fix, the limit tunables as a UI.
- From E1: Task 2 (already), the byte ceilings, Tasks 12-15 from this milestone, the three `FromOutside` rows, four of Task 11a's
  seven rows, two of Task 8's eight tests and two of Task 9's six.
- `ProfileWorkloadTests`' "D1 install exec" shape; the loopback Debian archive fixture revision 1 implied.
- Revision 1's three separate root (S) methods (one theory now), its `AUDIT_WRITE` conditionals, its two-day nomap option.

Candidates the review should weigh:
- **W3** whole (first to cut).
- **E1-9** (the card): the switch works through the API and is on by default.
- **Decided: deleted.** The `resolv.conf` bind (coordinator, 2026-11-18, from the spike): the engine does not bind it from the runtime
  folder with `--network none` (it lands in the overlay layer), so the condition held; `p-`'s mounts are exactly the five (with E1-6).

## Named-test counts

Counted by name against E1 Tasks 3-9 and 11a as specified (the reviewer's count: 93 tests, 49 marked (S)); revision 1 came to about
108 (about 58 (S)). This revision, by task: C0 +1; E1-3 −1 (the ceiling row); E1-7 −3 +1; E1-8 −2; E1-9 −2; W6 (Task 11a's seven) −4;
W1 +7 as built (the plan's four, plus the package list's hook, the `hosts`/`hostname` files, the image's environment and `PATH`; 18 rows, Sandbox 452 to 470); W2 +9 (its other changes are rows of existing theories; R2, R3, R4, R5
add four more, the sysctl row going if the trial fails); W3 +5; W4 +4. **About 104 named tests, about 55 (S).** Existing tests
changed in place (W2's list) are not counted twice.

## Risks

1. **Container root in a private workspace is the sandbox account on the host.** An escape through the runtime (runc 1.4.0 on APPSVR2,
   conmon, an exec, a leaked descriptor) now lands as the account that owns the Podman socket, every workspace's volume, every
   checkpoint and every egress socket, with the host's own network and no guard: other people's workspaces included. As 10001 it
   would have landed on a sub-uid whose access to those files is stopped by the 0700 folder above them, not by owning nothing. A
   kernel-level escape was never held by the uid. Kept between: D0's seccomp (no user namespaces, `io_uring`, `bpf`, `keyctl`,
   mounts), seven capabilities, no `SYS_ADMIN`/`NET_ADMIN`/`NET_RAW`/`SYS_PTRACE`, no network interface, read-only binds for every
   host-visible path. Keeping the runtime, Podman and the kernel patched becomes an operator duty, said in the README. Accepted for
   milestone 1 on the single-owner install; the release checklist's first item narrows it.
2. **What root can still reach that others share.**
   - **The runtime folder** (`/run/user/<sandbox uid>`, a tmpfs holding Podman's socket, its state and the seccomp profile): root
     could append to `/etc/hosts` and `/etc/hostname`, which are binds from it (confirmed on APPSVR2's Podman 5.7 by the spike: 20 MB
     to `hosts` landed on the host tmpfs), and fill it, stopping container creation for every workspace. The tmpfs is 2.9 GB on
     the login account (the sandbox account's was not read); one container's fill is bounded by its memory limit, so two at 2 GB
     can fill it; a full container refuses every exec until removed, and a stopped one keeps the fill. **Decided (R3):** W2's
     read-only binds of fixed files; both are proven (root gets `EROFS`, `umount` refused; the `hostname` bind by W2's rows).
   - **The H6 store** (100 GB for everyone): one workspace can fill it. The per-workspace quota is the multi-team tier's helper.
   - **In-container readings** (the cached free-space reading, the fingerprint, zips) can be made to lie by root, as a 10001
     process already could; containment never rested on them.
3. **Memory:** ten private workspaces at 2 GB each fill the host's working room; without the slice's `MemoryMax`, the host's OOM
   killer is not bound to pick a container. The host step is recommended before many people use the install.
4. **The core and the sandbox service carry every byte** with the ceilings cut; L1's H5 half measures it.
5. **The image grows to about 1.6 GB**; a first test build takes minutes, and each runtime rebuild replaces every container once.
6. **Date:** E1-3 is the largest task, on the path, and has not started.

## Open questions for the owner

- **Q1. A total memory cap.** Default: the 2 GB per-container default plus the recommended slice `MemoryMax=20G` as a host step at
  the next deploy. Or: no slice cap for now, and keep the per-container default as the only bound.

(The earlier questions are answered: sudo accepted for milestone 1, `curl | sh` dropped (in private workspaces, then everywhere by
the rooms-network ruling), shared rooms keep today's flags and get network under the org switch, nomap a plan of its own.)

## Contradictions with other documents (with rulings)

| # | This plan | The other document | Ruling |
|---|---|---|---|
| 1 | Network on by default | E1 rev 3: off on a new install, "until H6 or the floor" | This plan (owner, 2026-11-18; H6 done). E1's Decided 1 and 2 need the edit |
| 2 | The agent can be root (private keys) | Dev design owner decision 1, the spike's first lesson, recon C6.1; and the dev design's non-goal "arbitrary root for the agent: editing `/etc`, installing a local `.deb`" | This plan |
| 3 | Scratch and shared keys | Revision 1 gave them the one flag set; dev design "sealed scratch profile unchanged" | Resolved: they keep today's flags (the "Q3" ruling) |
| 4 | The replay reads the agent's list | Dev design anti-goal "agent-writable state that a privileged step later trusts" | This plan: names only, the agent's own container, the agent's own privilege (`sudo -n` as 10001), counts only |
| 5 | Commands set no `FromOutside` | E1 Task 7's binding point; slice 2's plan ("E1 supplies the signal"); E1's Risk 3 | This plan for milestone 1, with the cost recorded; Task 13 is deleted (rooms-network), so it does not return with it |
| 6 | Byte ceilings cut | E1 Task 3 | This plan. The sandbox's attempt cap: **E1 wins**, kept |
| 7 | The forwarder runs as container root in private containers | E1 Task 5 runs it as 10001 | This plan; nothing depends on its uid |
| 8 | Recon, its review and the D1 plan superseded | Those documents; recon `:882`'s spec edits still not made | This plan. One docs PR after acceptance edits the dev design and the undo spec |
| 9 | The prompt head changes in W5 | Egress §4 ("You can't install system packages") | This plan |
| 10 | Internal destinations unused by workspaces | The HA-first plan's list | This plan (E1 rev 3's own position) |
| 11 | `pipe-to-shell` dropped in private workspaces, then deleted | Approval modes §3 item 4 ("The hardline danger rules. Decided (Jeff, keep)": `danger:pipe-to-shell` is one of the three hardline constants), egress §4 (`:231`), the reach audit's 3.2 (KEEP) | This plan (the coordinator's "Q2" ruling); the deletion (`feat/rooms-network-pipe-deletion`) reverses a "Decided (Jeff, keep)" line, on the owner's ruling of 2026-11-18 ("If it gets in the way, remove it") |
| 12 | Two attempt caps | Revision 1 cut one; E1's binding point and Decided 10 rest on both | E1 wins (M3) |
| 13 | `SealProfile { Sealed, Shared, Private }`, fourteen variables, one security option for `p-` | E1 Task 6's two profiles, twelve variables, exactly two options | This plan; E1-6's three rows change as W2 lists |
| 14 | An undo's restore discards every root-layer change since the container was made | The undo spec (an undo restores one turn's files) | This plan; the README, the prompt and the undo spec say "only `/workspace` is kept" |
| 15 | A returning workspace may wait on a replay (only without W4, or after a rebuild) | Dev design goal 6 ("never waits on a package replay") | True with W4 for idle returns; a rebuild or an undo still replays |
| 16 | Checkpoint helpers keep 1 GB and 256 pids | Recon C6.3 ("the helper keeps taking the workspace's limits") | This plan |
| 17 | `sudo` is assumed to carry the proxy variables | The spike (fact 9a): `env_reset` and `secure_path` drop them, so `sudo npm -g`, `sudo pip`, `sudo curl`, `sudo git` have no network | Resolved, R1: `env_keep` in W1's sudoers file; one pinned row |
| 18 | A dev server can start (`sudo nginx`) | The spike: nobody, root included, can listen below 1024 (no `NET_BIND_SERVICE`) | Resolved, R2: the sysctl on trial in W2; else ports 1024 and up in W5's text |
| 19 | Root cannot write a host-visible `/etc` file (the `/etc` binds), "owns nothing" outside | The spike: the engine's `hosts` and `hostname` are writable binds on the runtime tmpfs; root's 20 MB landed there; a full container refuses every exec; a stopped one keeps the fill; a 4 GB figure would exceed the 2.9 GB tmpfs | Resolved, R3 and R7: read-only binds (`hosts` proven, `hostname` to be proved by W2); else the residual is accepted and on the release checklist |
| 20 | With the `hosts` bind replaced, `sudo` is quiet | The spike: with an image `hosts` and no matching hostname, every `sudo` warns `unable to resolve host <id>` | Resolved, R3: `Hostname` `localhost` and W1's `hosts` |
| 21 | The killer as `0:0` with `KILL` closes M2 | The spike confirms M2 on 5.7 and adds that the immediate path needs both too, and that `kill -KILL -- -pgid` exits 0 on a partial kill | Resolved, R4: a row for the immediate path; tests check the processes are gone, not the exit code |
| 22 | A detached root child is ended by the kill | The spike: a root `setsid` child escapes every group kill (a 10001 one does today); only removing or stopping the container ends it | Accepted, R4 |
| 23 | Commands may run with a tty | The spike: with a tty, `sudo`'s `use_pty` moves the command out of the group | Resolved, R5: `Tty = false` pinned |
| 24 | `pip install` and `npm install -g` work as typed | The spike: PEP 668 and `EACCES` | Resolved, R6, as amended by W1 (not for packages with data files: a venv or `sudo pip`): `/etc/pip.conf`, `/usr/local/etc/npmrc` prefix, agent-owned system purelib and `/usr/local/bin` (private workspaces only), `PATH` in the image; counts unchanged |
| 25 | The runtime is crun | The spike: runc 1.4.0 | Resolved, R8 |
| 26 | The seal compares the effective capability set | The spike: `CapAdd` is `[]`, `CapDrop` the default set minus the seven, spelled without `CAP_` in the compat API | Resolved, R8: the seal compares that spelling |
| 27 | The cgroup limit files are guarded by more than the mount | The spike: only the `ro` mount guards them (the review's M6 row, already in `what_root_still_cannot_do`, is needed) | Confirmed; no change |

## What was not verified

- No code was built or run for this plan. The Step 0 facts are the reviewer's laptop probe (Podman 4.9.3) and the spike's run on
  APPSVR2's Podman 5.7 / runc 1.4.0. **The spike's limits (R9):** the login user's Podman only; the `meshstead-sandbox` account was not
  touched; apt, npm and pip ran with `--network pasta`, not through the egress guard; `dotnet` was skipped; the tmpfs was not filled to
  2.9 GB (the bound was shown on a 64 MB container); the sysctl and a read-only `hostname` bind were not tried through the compat API.
- (Verified by W2: a read-only bind at `/etc/hostname` replaces the engine's own on Podman 5.7, through the compat API.)
  `resolv.conf` is not an engine bind with `--network none`, so its bind is deleted.
- That the sandbox account's containers sit under its `user@<uid>.service` slice, and its runtime tmpfs's size: confirmed by analogy
  only (R7); verify with `systemctl show user@<uid>.service -p MemoryMax` after applying the host step.
- That every toolchain honours the proxy variables (L1); the image's size and build time; that 2 GB is enough for a typical
  `dotnet build` (raise per install if not).
- The detached-root-child kill case (`sudo sh -c 'sleep 600 &'`, same group) is covered by W2's rows; a root child that calls `setsid`
  escapes every group kill (the spike), and only a stop or removal ends it.
- Hindsight was not searched.

## What changed in revision 2

| Review item | Applied as |
|---|---|
| M1 Step 0 on APPSVR2 | The spike ran it (2026-11-18); its facts and nine rulings (R1-R9) are in "Step 0 facts"; the `AUDIT_WRITE` conditionals are confirmed (not needed on 5.7) |
| M2 kill path | `KILL` as the seventh capability; killers as `0:0`; `PodmanSandboxRunner.cs` in W2's files; one (S) row |
| M3 sandbox attempt cap | Kept, with `a_flood_is_capped_before_the_core_is_dialled`; the ceiling cut stays |
| M4 replay | Only in a command with network, retried until a stamp exists; unknown names skipped and counted; counts only; run as 10001 through `sudo -n` |
| M5 contradictions and test list | `WorkspaceNetworkOff` throughout; scope by key; the final variable lists; the security-option rows; every test site the review listed |
| M6 nomap, floors | nomap a plan of its own (release checklist); "owns nothing" reworded; root cannot raise its limits and cannot write a host-visible `/etc` file (decided: read-only binds) |
| M7 memory | 2 GB default; helpers keep their limits; the total as a host step with the arithmetic |
| M8 W4 | Not cut; W3 first to cut; `IdleSeconds` as the fallback; the README and prompt say what persists and how long a background server lives |
| S1 | Capabilities follow the key ("Q3" ruling) |
| S2 | Release checklist and C0's README line (not code in milestone 1: the single-owner install sets the key) |
| S3 | W2's three (S) methods merged into one theory; W6 down to three rows; no loopback Debian archive; E1-8's and E1-9's deletions named; Bobcat specs named for E1-7 and W6; counts stated |
| S4 | `libicu76`, `/workspace/.dotnet/tools`, the hook owns the folder, the backup note |
| S5 | The pipe-to-shell rule lives in E1-7 |
| S6 | "On (the default)"; the default leaves no row, said in the README |
| S7 | The 180 s command time in the README and W5 |
| S8 | E1-8 and L1's H5 half may follow the first deploy by a day on a single-owner install |
| Dates | 4.5 days on the path from the table: earliest 11-23, realistic 11-25 to 11-26, 11-28 with a third round; the E1-3a lever |
| Contradictions | The reviewer's rulings; the five missed ones added (11-15), plus 16 |
