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
- **Capabilities follow the key (review S1, "Q3").** Only a person's own workspace (key `p-`) gets sudo and default-on
  network in milestone 1. A shared room's workspace (`r-`) and a scheduled check's scratch (`s-`) keep today's flags: uid 10001,
  no capabilities, read-only root, `no-new-privileges`. Root in a shared workspace would let one person's agent plant code
  outside `/workspace` for the next person's command, which voids E1-6's planted-profile floor between people.
- **sudo-root is accepted for milestone 1** on the single-owner install (review "Q1"); the README says plainly that container
  root is the sandbox account on the host. `--userns=nomap` is a plan of its own, not this milestone.
- **`KILL` is a seventh capability** and the killer runs as `0:0` (M2).
- **The sandbox's attempt cap stays** (M3); the byte-ceiling cut stays.
- **The `curl … | sh` card is dropped in private workspaces only** (review "Q2"), in E1-7; it stays in shared rooms. No other
  terminal rule changes in this milestone.
- **Memory:** 2 GB per container by default, helpers keep today's limits, and a total cap as a recommended host step (M7, "Q4").
- **W3 (the replay) is the first to cut, not W4** (M8).

**The guardrail test** (owner, 2026-11-17, in every brief and review): can the owner recover from the worst case (undo,
backups, audit)? Then don't gate it, log at most. Does the harm land on another person or a secret? Then a deterministic,
invisible floor is justified. A gate that fails both is a handicap: drop it. Privacy scoping between people stays.

## Scope

**Milestone 1 is:** a person's own workspace (`p-` keys) used from their private chat, with network on, the one image, the
private profile with sudo, the package list and its replay, idle stop, the org switch (default on), the prompt, and the proof
(an automated end-to-end test plus a live smoke and the H5 load check on a throwaway stack).

**Milestone 1 is not:** network or sudo in shared rooms (E1 Task 13 and a later ruling), plain HTTP and other ports (E1 Task 12;
apt is moved to https instead), the footer (E1 Task 14), the invisible-character strip (E1 Task 15), the outside-content signal
from commands (Cut 4), internal destinations for workspaces, declared servers and previews, per-workspace quotas (the
multi-team tier's quota helper), restic undo, `--userns=nomap` (its own plan). None of these blocks a person using milestone 1.

## Step 0 facts

**Laptop probe (reviewer, Podman 4.9.3, kernel 6.6; to be confirmed on APPSVR2's Podman 5.7 by the spike):**
- A command run as 10001 in a container made as `0:0` with the six capabilities, D0's profile and no `no-new-privileges`:
  `CapInh`, `CapPrm`, `CapEff`, `CapAmb` all zero; `CapBnd` the six; `NoNewPrivs 0`; `Seccomp 2`.
- `sudo -n true` and `sudo -n -i id` succeed with the six: **`AUDIT_WRITE` is not needed**, and D0 does not get in sudo's way.
  Under sudo, `CapPrm = CapEff = CapBnd`.
- Podman's inspect reports `CapAdd=[]` and `CapDrop` = its default set minus the added ones (as DP0 recorded); libpod's own
  `EffectiveCaps` lists the six. The seal therefore compares the effective set.
- As root: `unshare -U`, `unshare -m`, `mount -t tmpfs`, `chroot`, `mknod` are all refused; writing `memory.max` or `pids.max`
  is refused with `Read-only file system`, and **only the read-only mount refuses it** (the files are container root's).
- As root without `KILL`: `kill` and `pkill` of a 10001 process are refused.
- `timeout 2 sudo sleep 30` as 10001 ends at 2 s: 10001 can signal the `sudo` front process and sudo relays TERM.
- As root, appending 100 MB to `/etc/hosts` **succeeds and lands on the host**: `/etc/hosts` and `/etc/hostname` are read-write
  binds from the engine's runtime folder (`/run/user/<uid>/containers/…/userdata`, a tmpfs); host tmpfs use went 1 MB → 96 MB.
- A root-made 0700 folder and 0600 file in `/workspace`: owned on the host by the account running Podman; as 10001, `cat`,
  `ls` and `rm -rf` are refused.

**Step 0 facts (to be filled from the spike report at `.superpowers/sdd/ws-spike/report.md`):** on APPSVR2's Podman 5.7 with
runc, in the login user's Podman only. Each line below is replaced by the spike's reading in a final commit before any task
is briefed:
- sudo with the **seven** capabilities (the six and `KILL`): works / does not. `AUDIT_WRITE` needed: yes / no.
- Root `kill` of a 10001 process with `KILL`: works / refused. A timed-out `sudo` command and a detached root child
  (`sudo sh -c 'sleep 600 &'`): ended by a `0:0` killer / not.
- Root write to `memory.max`, `pids.max`: refused (how) / allowed.
- Root write to `/etc/hosts`, `/etc/hostname`, `/etc/resolv.conf`, `/run/.containerenv`: which are read-write binds from the
  runtime folder; whether a read-only bind of a service-written file at that path replaces the engine's own (`EROFS` for root).
- The runtime folder's tmpfs size on the host, and whether the sandbox account's containers sit under its `user@<uid>.service`
  slice (for the M7 host step).

Laptop facts are marked "laptop Podman 4.9.3; confirmed on APPSVR2 by the spike" where the plan relies on them.

## Architecture (what changes, in one screen)

- **Three flag sets, chosen by the key** (E1-6's profile record, widened):
  - **Private** (`p-`): created as user `0:0` (the init process and the forwarder are container root); every command runs as
    `10001:10001` and holds no capability until it runs `sudo`. `CapDrop ALL`, `CapAdd` CHOWN, DAC_OVERRIDE, FOWNER, FSETID,
    SETUID, SETGID, KILL (the seven; no `AUDIT_WRITE`, laptop Podman 4.9.3; confirmed on APPSVR2 by the spike). **No
    `no-new-privileges`.** D0's seccomp option. A **writable** root. `--network none`. Mounts: the volume at `/workspace`, its own
    egress folder read-only at `/run/meshstead` (E1-6), and **read-only binds** of three fixed files the service writes once
    (`hosts`, `hostname`, `resolv.conf`) at their `/etc` paths, in place of the engine's writable ones (Risk 2).
  - **Shared** (`r-`): E1-6's workspace profile as planned there: today's flags (10001, no capabilities, read-only root,
    `no-new-privileges`), the egress folder mount, network decided by the room (off in milestone 1).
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
    rule, W6's shared-room refusal. Sandbox and Core tests stay plain xUnit.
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
  passes `User = "10001:10001"` explicitly. The only `0:0` execs are the killers (`GroupKiller` and the plain group KILL), which
  run fixed text with the group id as their argument. Nothing else in the image is relied on to be setuid.
- **W2: what root in a private container still cannot do** (one (S) theory): make a user namespace or a mount, `chroot`,
  `mknod`, add a network interface or reach any address with the proxy unset, write its egress folder, raise its own memory or
  pids limit, write a host-visible `/etc` file, see a host path but its volume, gain a capability outside the seven.
- **W2: capabilities follow the key.** Only a `p-` key's container has the seven, a writable root and no
  `no-new-privileges`; `r-` and `s-` containers are exactly today's flags plus E1-6's mount rule. A container whose flags
  belong to another key's set differs from the seal.
- **E1-3, E1-4: the core decides before any lookup; the key is the socket's; attempts are capped before any work, in the
  sandbox and in the core; no platform secret in a container** (E1's binding points, unchanged).
- **W2, E1-6: one seal, exact.** A container that differs in user, the effective capability set, `no-new-privileges`
  (present on `p-`, absent on the others), seccomp, root-filesystem mode, mounts or environment is replaced at its next use.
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
`record-packages`, `replay-packages`, `policy-rc.d`, `hosts`, `hostname`, `resolv.conf`); `README.md` (the image section); the two
test build contexts (`PodmanFixture.cs`, `SandboxEndToEndTests.cs`) gain the folder. Test: Sandbox `Seal/RuntimeImageTests.cs` (new).

**Contents:**
- **Toolchains, pinned:** the .NET 10 SDK copied from `mcr.microsoft.com/dotnet/sdk:10.0` by digest, with `libicu76` from Debian
  (`dotnet` fails without ICU); `uv` from `ghcr.io/astral-sh/uv` by digest; pnpm by exact version through npm; mise as a pinned
  release binary checked against its published SHA-256 (no `curl | sh` in the build); from Debian: `build-essential ripgrep
  sqlite3 socat unzip xz-utils less file sudo ca-certificates`. Base images by digest.
- **sudo:** `/etc/sudoers.d/agent` (root, 0440): `agent ALL=(ALL) NOPASSWD: ALL` and
  `Defaults env_keep += "HTTP_PROXY HTTPS_PROXY http_proxy https_proxy NO_PROXY no_proxy NODE_USE_ENV_PROXY"`.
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
- **Fixed `/etc` files** for W2's read-only binds: `hosts` (`127.0.0.1 localhost`, `::1 localhost`), `hostname` (`workspace`), an
  empty `resolv.conf`. The service writes them once beside the seccomp profile (W2).
- **Tool settings without env files** (E1 runs `bash --noprofile --norc`): `/etc/npmrc` (`update-notifier=false`, `fund=false`);
  the image's `ENV PATH` adding `/workspace/.local/bin`, mise's shims and `/workspace/.dotnet/tools` (written out; `~` does not
  expand in `ENV`). Telemetry off goes in the seal's environment (W2).
- `LABEL meshstead.workspace-image="1"`.

**Tests (plain facts, two theories):** `RuntimeImageTests.the_image_has_its_toolchains` (rows: `dotnet --version`, `pnpm`,
`uv`, `rg`, `sqlite3`, `gcc`, `mise`, `socat -V`, `node`, as 10001); `the_apt_and_sudo_files_are_root_owned_and_strict` (sudoers 0440
and `visudo -c` passes; `/etc/apt` not writable by 10001; every source `https://`; both apt proxy lines present). Mutations
(sampled): leave one `http://` source; make the sudoers file 0644; drop `libicu76`.

Commit `feat(image): one workspace image: toolchains, sudo, apt over https through the proxy, and the package list`.

---

### W2 [Opus, T3]: The private profile: sudo, `KILL`, a writable root, no `no-new-privileges`, read-only `/etc` binds

**Start after the spike's Step 0 facts are folded in** (above). No network needed. Lands before or after E1-6; the second rebases
(both edit `SealFlags.cs`). If E1-6 lands first, W2 adds the private set to its profile record; if W2 lands first, it adds the
key test to today's single flag set and E1-6 turns it into the record.

**Files:**
- `src/Meshstead.Sandbox/SealFlags.cs`: for `p-` keys only: `ContainerUser = "0:0"` (new; `User = "10001:10001"` stays the exec
  user); `CapAdd` the seven; `ReadonlyRootfs = false`; `SecurityOpt` = the profile's option alone; three read-only file binds
  (`hosts`, `hostname`, `resolv.conf`) from the service's profile folder, which `ProfileFile` already writes and passes to Podman.
  `Difference` compares the **effective** capability set (Podman's report: `CapDrop` = its default set minus the added ones),
  requires the root writable and `no-new-privileges` absent for `p-`, and present for `r-` and `s-` (unchanged there). For every
  non-scratch key the environment gains `DOTNET_CLI_TELEMETRY_OPTOUT=1` and `DOTNET_NOLOGO=1`; the sealed set gains them too.
  **Final lists:** sealed seven variables (E1's five and the two); private and shared fourteen (E1's twelve and the two).
- `src/Meshstead.Sandbox/PodmanSandboxRunner.cs:553-558`: the killer exec (`GroupKiller`, and the plain group KILL) runs as
  `0:0`. `GroupKiller` reads `kill -0`'s `EPERM` as "the group is gone" (`:66-68`), which a 10001 killer gets for a group of root
  processes; as `0:0` with `KILL` it gets the truth. The `timeout` wrapper (`:49-51`) keeps running as 10001.
- `src/Meshstead.Sandbox/HelperFlags.cs:89-93`: checkpoint helpers get their own list `["no-new-privileges", profile option]` and
  **their own limits** (`HelperMemoryMb = 1024`, `HelperPidsLimit = 256`, today's figures), so the raise below does not reach them.
- `src/Meshstead.Sandbox/SandboxSettings.cs`: defaults `MemoryMb` 1024 → **2048**, `Cpus` 1 → 2, `PidsLimit` 256 → 1024, `TmpfsMb`
  → 512. Operator settings, as today; the README shows the total (below).
- `README.md`: the private profile, what root can and cannot do in it, the residual (Risk 1) in plain words, the memory total and
  its host step, "only `/workspace` is kept; system changes last until the container is rebuilt; prefer installs under
  `/workspace`", and that `podman volume export` backups can now hold setuid files owned by uid 0 (extract without restoring
  owners).

**The memory total.** Each container's limit is a ceiling, not a reservation; nothing caps the number of live containers (a
person with seven agents has seven `p-` workspaces). On a 28 GB host: 28 − Postgres 1 − core 2 − sandbox service 0.5 − about 4
for the system, page cache, the runtime tmpfs and other services (an assumption) ≈ **20 GB for workspaces**, which is ten
containers at a 2 GB ceiling, or five at 4 GB. **Recommended host step (owner's go; unverified until the spike reads the slice):**
`MemoryMax=20G` and `MemorySwapMax=0` on the sandbox account's `user@<uid>.service` (a drop-in), so an overrun is killed inside
the slice, never Postgres. Admin → Sandbox shows the per-container limit and the slice's `MemoryMax` when the service can read it.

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
  "the `/etc/hosts` bind read-write".
- `Seal/ProfileTests.cs:121`, `:208`, `:360` (exact `SecurityOpt`): per key. `:345-347` (mount refused) stays.
- `Seal/LifecycleTests.cs:221` "writable root" and `:222` "user 0": the matching shape for a private key; `:228-238` (containers
  made by hand with older options): rebuilt per key, plus one private row with `no-new-privileges` (replaced).
- `Seal/ProfileWorkloadTests.cs:88`, `:246-255`: the workload shapes become the private set; the "D1 install exec" shape is deleted.
- **Unchanged:** `Seal/CheckpointTests.cs:598` (helpers keep `no-new-privileges`); `Seal/ComposeSealTests.cs:195-200`
  `the_sandbox_cannot_gain_privileges` (the sandbox *service's* own compose container keeps `no-new-privileges:true`).
- **E1-6's rows that change with this task:** "eleven or thirteen variables" → "thirteen or fifteen"; "a third security option"
  stays for `r-`/`s-` and becomes "a second security option" for `p-`; "exactly two mounts" becomes "exactly the five" for `p-`.

**New rows** (full proofs):
- **(S)** `sudo_gives_root_inside_and_nothing_outside_the_seven` (`sudo id -u` = 0; under sudo `CapEff` = the seven exactly).
- **(S)** `what_root_still_cannot_do` (one theory; each row with its control). Rows: `unshare -U` (control: none, the profile
  refuses for every uid); `mount -t tmpfs` (control: a hand-made container under `seccomp=unconfined` mounts, so the profile is
  what refuses); `ip link add` (refused); a raw `connect()` to 1.1.1.1:443 with every proxy variable unset (`ENETUNREACH`; only
  `lo`); write `/run/meshstead` (`EROFS`, after E1-6); write `memory.max` and `pids.max` (refused; control: the files are
  owned by container root, so the read-only mount is what refuses); append to `/etc/hosts` (`EROFS`; control: a container made
  without the binds lets root write it); `/proc/1/root` shows only the container's own root.
- **(S)** `a_timed_out_sudo_command_and_its_root_children_are_ended` (`sudo sh -c 'sleep 600 & sleep 600'` with a 2 s budget:
  nothing of it left afterwards). Mutation: the killer as 10001 → red.
- **(S)** `a_shared_or_scratch_workspace_has_no_sudo` (an `r-` and an `s-` key: `sudo -n true` fails, `CapBnd` zero).
- `apt_and_dpkg_run_under_sudo_in_a_writable_root` (a local `.deb` the test builds, `sudo dpkg -i`; no network needed).

**Mutations (S):** keep `no-new-privileges` on `p-` → `sudo_gives_root…` red; add `NET_ADMIN` → the interface row red; drop
`KILL` or run the killer as 10001 → the timed-out row red; compare `CapAdd` literally → the container is replaced on every command
(the existing two-consecutive-commands row) red; drop the profile option → the mount row red; drop the `/etc` binds → the hosts row
red; give `r-` the private set → `a_shared_or_scratch…` red; run commands without `User` → `a_command_runs_as_the_agent…` red.

Commit `feat(sandbox): a person's own workspace runs the agent with passwordless sudo; shared and scratch workspaces unchanged`.

---

### E1-6 [Opus, T3]: The workspace profile's mount and the forwarder (as E1 Task 6, with the key-based sets)

As E1 Task 6, after E1-4, E1-5 and W2 (or before W2; see W2), with the three sets above: `SealProfile { Sealed, Shared, Private }`
chosen by the key. Every (S) row of E1 Task 6 stays, with W2's three row changes. **Deploy:** the runtime image rebuilt as the
sandbox user first (README step), W1's image included; every container is replaced once at its next use.

---

### E1-7 [Opus]: A command's window, its Network line, and the private-chat card rule (as E1 Task 7, with one cut, one addition)

As E1 Task 7, after E1-3a.
- **Cut 4:** commands do **not** set `ToolResult.FromOutside` in milestone 1. Network is open only in private chats, where an
  outside-content mark leads only to cards for the owner's own skills and jobs. The cost, recorded: a page fetched with `curl`
  can drive a skill or job save with no card where `web_fetch` cannot, and a skill saved that way can be used in a shared room
  later. E1's Risk 3 names the mark as its mitigation and is edited. The signal returns with E1 Task 13. Deleted:
  `an_allowed_connection_reaches_the_stored_step_as_outside`, `a_turn_that_curled_a_page_gets_the_skill_save_gate`,
  `a_turn_whose_command_reached_the_internet_cannot_save_a_job`.
- **Addition (review "Q2"):** `CommandRun.Need` skips the `pipe-to-shell` danger when the workspace's scope is a person (three
  lines). The rule does not match `| sudo sh`, `bash <(curl …)` or `sh -c "$(curl …)"`, and `npm install` runs lifecycle scripts
  from the network uncarded, so in a person's own workspace it stops nothing; it stays in shared rooms. One Bobcat spec:
  `curl_piped_to_a_shell_runs_without_a_card_in_a_private_chat_and_asks_in_a_shared_room`. Mutation: skip by tool rather than
  scope → the shared-room half red.
- **Kept:** the window opens and closes however the command ends (S), the Network line always last (S), `python3 -P`.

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
- The core sets `RunRequest.Network = true` when the command's window opened with the policy on (org on, private room). Nothing
  else ever replays: file tools, zips, exports, fingerprints, shared-room turns and a switched-off org create containers without it.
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
of it sits in the runtime tmpfs.

**Rows:** **(S)** `a_stopped_private_container_keeps_what_root_installed_and_starts_on_the_next_command`; **(S)**
`a_stopped_container_that_differs_from_the_seal_is_replaced_not_started`; `the_service_start_stops_private_workspaces_and_removes_the_rest`;
`a_restore_still_removes_the_container`. Mutations: start a mismatching container → its row red; remove on idle → the first row red.

Commit `feat(sandbox): an idle private workspace is stopped, not removed, so what was installed stays`.

---

### W5 [Pi candidate; Opus review]: The prompt and the README (E1 Task 10 folded in)

**Files:** `src/Meshstead.Agent/Turns/PlatformPrompt.cs` (the workspace block, Copy: one text true for private and shared
workspaces); `tests/Meshstead.Core.Tests/PlatformPromptTests.cs` (the one pin, replacing E1 Task 10's); `README.md` ("The
workspace": network, sudo where it applies, toolchains, the list, what persists, the idle period, the 180 s default command time
and the agent's `CommandSeconds` up to 630 s for a first `dotnet restore` or a large `apt install`). One cache miss. Deploys with E1-7.

---

### W6 [Opus]: The milestone test (E1 Task 11a, narrowed)

After E1-3, E1-6, E1-7 and W2. Changes no production code. **File:** `tests/Meshstead.Web.Tests/Seal/WorkspaceEndToEndTests.cs`
(E1 Task 11a's setup: `RealSandbox`, the real `EgressListener`, a fake policy source, the strict resolver, loopback HTTPS upstreams
under a test CA).

**Rows (three):**
- **(S)** `a_private_workspace_can_pip_install_through_the_guard`. Control: the switch off → refused, and the line says why.
- **(S)** `a_shared_room_cannot_reach_the_internet_even_through_a_persons_workspace` (a `p-` key, a shared room), a Bobcat spec.
- `a_dev_server_started_in_one_command_answers_in_the_next` (`python3 -m http.server 8000 &`, then `curl -s localhost:8000`;
  `NO_PROXY` keeps it local).

**Deleted from E1 Task 11a** (each proved elsewhere): the internal-targets row (E1-3's table and W2's proxy-unset row), the token row
(E1-4's (S) row and `a_run_inherits_nothing_from_the_service`), `curl_to_a_plain_http_address_is_refused_with_the_reason` (E1-3's
`HttpNotOpen` row), `a_raw_socket_still_gets_enetunreach` (W2's theory), `a_planted_struct_py_does_not_shadow_in_execute_code` (E1-7
pins the `-P` argv; the behaviour is Python's). No apt row and no loopback Debian archive (L1 proves apt).

Mutations: leave the forwarder out → the pip row red; read the policy on → the control red; key the room rule on `r-` → the
shared-room spec red.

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
| 7 Windows and Network line | **needed** | Cut: `FromOutside` from commands; added: the private-chat pipe-to-shell rule |
| 8 Org switch | **needed**, inverted | Default on; plain on/off; audit rows; may follow the first deploy by a day |
| 9 Admin card | wanted, off the critical path | |
| 10 Prompt head | folded into W5 | |
| 11a Milestone test | folded into W6 (three rows) | |
| 12 Plain HTTP, ports | **deferred** | apt moved to https (W1) |
| 13 Room switch | **deferred** | Shared rooms stay off, and keep today's flags |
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
| `MemoryMax=20G`, `MemorySwapMax=0` on the sandbox account's `user@<uid>.service` (W2's total) | **Owner go** (recommended; the spike first confirms the containers sit under that slice) |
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
2. **Capabilities follow the key**: `p-` private; `r-` and `s-` today's flags (the coordinator's "Q3" ruling).
3. **apt over https** through an apt proxy file in the image: E1 Task 12 is not needed.
4. **Byte ceilings cut; both attempt caps kept.**
5. **No outside-content signal from commands** until shared rooms can have network (Cut 4).
6. **`pipe-to-shell` asks only in shared rooms.** The other nine terminal rules are unchanged in this milestone (the review's
   table marks five as candidates to loosen later, with L1's transcript in hand).
7. **`KILL` is the seventh capability**; the killers run as `0:0`.
8. **The engine's writable `/etc` files are replaced by read-only binds** of fixed files the service writes (the spike confirms the
   list and that the engine then leaves the path alone).
9. **Limits:** 2 GB, 2 CPUs, 1024 pids, 512 MB `/tmp` per private or shared container (operator settings); helpers keep 1 GB and 256.
10. **Idle stop instead of removal** for private keys (W4); if it slips, a longer `IdleSeconds`.
11. **The replay reads names only, runs as 10001 through `sudo -n`, only in a command with network, retries until it succeeds,
    and reports counts.** First to cut.
12. **Telemetry off by default** (`DOTNET_CLI_TELEMETRY_OPTOUT`).

## Release checklist (not milestone 1; each must be true before a public release)

- **Container root is not the sandbox account.** Plain `--userns=nomap` shifts every existing id by one; under it a nomap helper
  cannot write the existing checkpoint store, and the image may be copied per mapping (recon C6.2, review CR2), none of it
  probed. A candidate that avoids the shift is an explicit map sending only container uid 0 to a spare sub-id. It is a plan of its
  own with probes and a migration (the reviewer's guess: one to two weeks with T3).
- Network reads as off, with a sentence on the Network line, while `MESHSTEAD_HOST_ADDRESSES` is unset (a host with a public
  address is otherwise reachable on that address through the guard).
- E1-8 and L1's H5 half done; the README's rationale paragraph for passwordless sudo with `no-new-privileges` off.
- A per-workspace disk quota (the multi-team tier's helper), since one workspace can fill the H6 store for everyone.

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
- **The `resolv.conf` bind**, if the spike finds the engine does not bind it writable with `--network none`.

## Named-test counts

Counted by name against E1 Tasks 3-9 and 11a as specified (the reviewer's count: 93 tests, 49 marked (S)); revision 1 came to about
108 (about 58 (S)). This revision, by task: C0 +1; E1-3 −1 (the ceiling row); E1-7 −3 +1; E1-8 −2; E1-9 −2; W6 (Task 11a's seven) −4;
W1 +2; W2 +5 (its other changes are rows of existing theories); W3 +5; W4 +4. **About 99 named tests, about 53 (S).** Existing tests
changed in place (W2's list) are not counted twice.

## Risks

1. **Container root in a private workspace is the sandbox account on the host.** An escape through the runtime (crun or runc,
   conmon, an exec, a leaked descriptor) now lands as the account that owns the Podman socket, every workspace's volume, every
   checkpoint and every egress socket, with the host's own network and no guard: other people's workspaces included. As 10001 it
   would have landed on a sub-uid whose access to those files is stopped by the 0700 folder above them, not by owning nothing. A
   kernel-level escape was never held by the uid. Kept between: D0's seccomp (no user namespaces, `io_uring`, `bpf`, `keyctl`,
   mounts), seven capabilities, no `SYS_ADMIN`/`NET_ADMIN`/`NET_RAW`/`SYS_PTRACE`, no network interface, read-only binds for every
   host-visible path. Keeping the runtime, Podman and the kernel patched becomes an operator duty, said in the README. Accepted for
   milestone 1 on the single-owner install; the release checklist's first item narrows it.
2. **What root can still reach that others share.**
   - **The runtime folder** (`/run/user/<sandbox uid>`, a tmpfs holding Podman's socket, its state and the seccomp profile): root
     could append to `/etc/hosts` and `/etc/hostname`, which are binds from it (laptop Podman 4.9.3; confirmed on APPSVR2 by the
     spike), and fill it, stopping container creation for every workspace. **Decided:** W2's read-only binds of fixed files, and
     a row proving root gets `EROFS` (control: without the binds root writes it).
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

(The earlier questions are answered: sudo accepted for milestone 1, `curl | sh` dropped in private workspaces, shared rooms keep
today's flags, nomap a plan of its own.)

## Contradictions with other documents (with rulings)

| # | This plan | The other document | Ruling |
|---|---|---|---|
| 1 | Network on by default | E1 rev 3: off on a new install, "until H6 or the floor" | This plan (owner, 2026-11-18; H6 done). E1's Decided 1 and 2 need the edit |
| 2 | The agent can be root (private keys) | Dev design owner decision 1, the spike's first lesson, recon C6.1; and the dev design's non-goal "arbitrary root for the agent: editing `/etc`, installing a local `.deb`" | This plan |
| 3 | Scratch and shared keys | Revision 1 gave them the one flag set; dev design "sealed scratch profile unchanged" | Resolved: they keep today's flags (the "Q3" ruling) |
| 4 | The replay reads the agent's list | Dev design anti-goal "agent-writable state that a privileged step later trusts" | This plan: names only, the agent's own container, the agent's own privilege (`sudo -n` as 10001), counts only |
| 5 | Commands set no `FromOutside` | E1 Task 7's binding point; slice 2's plan ("E1 supplies the signal"); E1's Risk 3 | This plan for milestone 1, with the cost recorded; returns with Task 13 |
| 6 | Byte ceilings cut | E1 Task 3 | This plan. The sandbox's attempt cap: **E1 wins**, kept |
| 7 | The forwarder runs as container root in private containers | E1 Task 5 runs it as 10001 | This plan; nothing depends on its uid |
| 8 | Recon, its review and the D1 plan superseded | Those documents; recon `:882`'s spec edits still not made | This plan. One docs PR after acceptance edits the dev design and the undo spec |
| 9 | The prompt head changes in W5 | Egress §4 ("You can't install system packages") | This plan |
| 10 | Internal destinations unused by workspaces | The HA-first plan's list | This plan (E1 rev 3's own position) |
| 11 | `pipe-to-shell` dropped in private workspaces | Approval modes §3.4 ("hardline … keep"), egress §4 (`:231`), the reach audit's 3.2 (KEEP) | This plan (the coordinator's "Q2" ruling); kept in shared rooms |
| 12 | Two attempt caps | Revision 1 cut one; E1's binding point and Decided 10 rest on both | E1 wins (M3) |
| 13 | `SealProfile { Sealed, Shared, Private }`, fourteen variables, one security option for `p-` | E1 Task 6's two profiles, twelve variables, exactly two options | This plan; E1-6's three rows change as W2 lists |
| 14 | An undo's restore discards every root-layer change since the container was made | The undo spec (an undo restores one turn's files) | This plan; the README, the prompt and the undo spec say "only `/workspace` is kept" |
| 15 | A returning workspace may wait on a replay (only without W4, or after a rebuild) | Dev design goal 6 ("never waits on a package replay") | True with W4 for idle returns; a rebuild or an undo still replays |
| 16 | Checkpoint helpers keep 1 GB and 256 pids | Recon C6.3 ("the helper keeps taking the workspace's limits") | This plan |

## What was not verified

- No code was built or run for this plan. The Step 0 facts above are a laptop probe on Podman 4.9.3 by the reviewer; APPSVR2's
  Podman 5.7 readings come from the spike and are folded in before briefing.
- That a read-only bind at `/etc/hosts` (and `hostname`, `resolv.conf`) suppresses the engine's own on Podman 5.7, and which files it
  binds with `--network none` (the spike).
- That the sandbox account's containers sit under its `user@<uid>.service` slice, and the runtime tmpfs's size (the spike).
- That every toolchain honours the proxy variables (L1); the image's size and build time; that 2 GB is enough for a typical
  `dotnet build` (raise per install if not).
- The detached-root-child kill case is reasoning until W2's row runs.
- Hindsight was not searched.

## What changed in revision 2

| Review item | Applied as |
|---|---|
| M1 Step 0 on APPSVR2 | The spike runs it; a marked block awaits its facts; the `AUDIT_WRITE` conditionals replaced by the laptop facts, marked for confirmation |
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
