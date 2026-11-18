# One Workspace: Network, Toolchains and sudo in Every Workspace: Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: superpowers:subagent-driven-development (or superpowers:executing-plans). Steps use checkbox (`- [ ]`) syntax. Paste Block 1 of `/home/jeff/source/porchlight/.superpowers/briefs/idiom-gate.md` into every implementer brief for a task that touches Wolverine, Marten or Wolverine.HTTP code (E1-3, E1-7, E1-8), and Block 2 into every review prompt for those tasks. The gate does not apply to `src/Meshstead.Sandbox` (no Wolverine or Marten there).

**Revision 1**, read on `origin/dev` **a0f01a7**. It replaces the D1 plan (`docs/superpowers/plans/2026-11-18-d1-install-by-name.md`,
PR #94, not merged), which is withdrawn: its install tool, its image-build helper and its whole "dev workspace" tier are dropped.

**Goal (milestone 1):** in a private chat, an agent's workspace behaves like a normal Linux machine. It can `git clone` over
https, `npm install` / `pnpm install`, `pip install` / `uv pip install`, `dotnet restore` / `dotnet build`, `sudo apt install`,
start a dev server in the background and read its output in later commands. Every connection goes out through the core's
guard; the floors stay invisible.

**Decisions already taken by the owner (2026-11-17/18), not reopened here:**
1. **One workspace, one image, one profile.** No "dev workspace" tier, no "Turn on dev" switch, no second image.
2. **Network through the egress guard.** The org switch is a plain on/off with an audit row, **default on** for private
   workspaces. The floors (no LAN, no special addresses, no Meshstead services, no secrets in names) are invisible. The
   connector floor is merged (#101); the forwarder (E1 Task 5) is built on `feat/egress-5` and its security review is redone.
3. **Toolchains in the one runtime image:** today's Node 24, Python 3, git, curl, jq, plus the spike's set: the .NET 10 SDK,
   pnpm, uv, build-essential, ripgrep, sqlite3, socat, mise. About 1.6 GB, stored once, inside the H6 store (live: a 100 GB
   XFS loop file with `prjquota`).
4. **Identity:** the normal user `agent` (uid 10001; volumes unchanged) with **passwordless `sudo`** (setuid `sudo` in the
   image). That requires dropping `no-new-privileges` from workspace containers, deliberately. The bounding set is CHOWN,
   DAC_OVERRIDE, FOWNER, FSETID, SETUID, SETGID (plus AUDIT_WRITE if `sudo` needs it). The root layer is writable so apt
   works. Packages survive a stop and start in the container's layer; a dpkg hook keeps a list in the workspace, and the list
   is replayed when a container is made again. `sudo -i` gives a root shell. D0's seccomp profile, the CPU, memory and pids
   limits, and the unprivileged host user all stay. The D1 install tool and its image-build helper are dropped.
5. **No network interface at all:** the only way out is the forwarder's socket, so unsetting the proxy variables, even as
   root, bypasses nothing.

**The guardrail test** (owner, 2026-11-17, in every brief and review): can the owner recover from the worst case (undo,
backups, audit)? Then don't gate it, log at most. Does the harm land on another person or a secret? Then a deterministic,
invisible floor is justified. A gate that fails both is a handicap: drop it. Privacy scoping between people stays.

## Scope

**Milestone 1 is:** private workspaces (`p-` keys, private rooms) with network on, the one image, the one profile with sudo,
the package list and its replay, the org switch (default on), the prompt, and the proof (an automated end-to-end test plus a
live smoke on a throwaway stack).

**Milestone 1 is not:** shared rooms with network (E1 Task 13), plain HTTP and other ports (E1 Task 12: apt is moved to https
instead), the footer (E1 Task 14), the invisible-character strip (E1 Task 15), the outside-content signal from commands
(see Cut 4), internal destinations for workspaces (the HA-first plan's list, Milestone D there), declared servers and
previews (former D3, D4), per-workspace quotas (the multi-team tier's quota helper), restic undo (former D2), nomap. None of these blocks a person using
milestone 1.

## Architecture (what changes, in one screen)

- **The container.** Created as user `0:0` (the init process and the forwarder run as container root), every command run as
  `10001:10001` (the agent: no capabilities at all until it runs `sudo`). `CapDrop ALL`, `CapAdd` the six (and AUDIT_WRITE if
  W2's Step 0 shows sudo needs it), **no `no-new-privileges`**, D0's seccomp option, a **writable** root, `--network none`,
  one volume at `/workspace`, its own egress folder read-only at `/run/meshstead` (E1 Task 6), a size-limited `/tmp`. Container
  root is root only inside the rootless user namespace: on the host it is the unprivileged sandbox account.
- **The image.** One `deploy/sandbox-runtime.Dockerfile` with the toolchains, `sudo` and a sudoers file, apt reading Debian
  over https through `127.0.0.1:3128`, `policy-rc.d` (no service starts on install), the dpkg hook and the replay script, the
  forwarder (E1 Task 5).
- **Packages persist** in the container's layer while the container exists. The idle reap **stops** a workspace's container
  instead of removing it (W4), so a returning workspace keeps its packages with no replay. When a container is made again
  (a seal change, an image rebuild, an undo's restore, a delete), the sandbox replays the list before the first command and
  says so in that command's result (W3).
- **The network** is E1's path, unchanged: forwarder → socket → the sandbox's framing → the core's gate (`EgressDecision`, one
  decision before any lookup) → `GuardedConnector` with the floor. Only while a command runs (E1's windows).
- **The switch** is `Organization.WorkspaceNetwork`, read as **on** when unset, plain on/off by an admin with an `OrgAudit` row;
  off cuts every open relay at once.

## Global Constraints

As the E1 plan's (branches, foreground commands on APPSVR2, tests first), with these changes:
- **Branches:** a worktree from a freshly fetched `origin/dev` per task, branch `feat/ws-<task>`, PR to `dev`. Never stack.
- **Commands:** .NET through `R=/home/jeff/source/porchlight/.superpowers/remote-test.sh` (`$R <wt> tests/<project>
  --filter-class "*X*"`, the full suite of each touched project before a commit); web through
  `/home/jeff/source/porchlight/.superpowers/remote-web.sh`. Nothing heavy on the laptop. Codegen on a scratch copy after a
  task that adds or changes an endpoint or handler (E1-3, E1-8), as E1 says.
- **Tests, sized to risk** (the 2026-11-18 rule: no sprawl).
  - **Floors get full mutation proofs:** the egress path (E1-3, E1-4, E1-6), the profile change (W2: sudo, no-new-privileges,
    capabilities, the seal), the switch's cut (E1-8). Rows marked **(S)**.
  - **Plain code** (the image, the replay, the prompt, the admin card) gets one or two named mutations by the implementer and at
    most six sampled by the reviewer; a surviving mutant there is noted and accepted.
  - Fix a weak test by tightening its assertion or deleting it, not by adding methods; prefer one table-driven theory. Every PR
    reports test counts before and after.
  - **Bobcat specs** (`docs/testing.md`) for every new Web test that states a rule (the switch, the window's refusals as a person
    sees them). Sandbox and Core tests stay plain xUnit.
- **No real network in automated tests** (E1's fakes: the strict resolver, the loopback upstreams with a test CA). Only L1
  reaches the internet, on a throwaway stack, with the owner's go.
- **Test images** are tagged by a hash of their build context (the fix on `feat/egress-5`, commit 4383916), never a shared tag.
  The bigger image makes a first build several minutes long; the tag is built once per context.
- **Review:** every task gets an Opus review with a "what can be deleted" pass. **T3 deep reviews** that re-run the (S) mutations:
  E1-3, E1-4, E1-6, W2. Green CI is not review; there is no CI and none is added.
- **Host:** no task runs anything as root or as the sandbox user, or touches `/srv/porchlight` outside the deploy routine.

## Binding points

- **W2: the agent has no capability until it runs `sudo`.** Every exec into a workspace container passes `User = "10001:10001"`
  explicitly; a command's process holds empty effective, permitted and ambient sets. `sudo` (setuid root) gives root with at most
  the bounding set. Nothing else in the image is relied on to be setuid.
- **W2: what root still cannot do.** Create a user namespace, mount anything, load BPF, call `keyctl` (D0's profile, unchanged);
  add a network interface or reach any address but the forwarder's loopback port (no interface, no `NET_ADMIN`, `NET_RAW`); see
  any host path but its volume and its own read-only egress folder; gain a capability outside the bounding set.
- **E1-3, E1-4: the core decides, before any lookup;** the key is the socket's; no platform secret in a container (E1's binding
  points, unchanged).
- **W2, E1-6: one seal, exact.** A workspace container that differs in user, capabilities (the effective set, compared as
  Podman reports it), `no-new-privileges` present, seccomp, root-filesystem mode, mounts or environment is replaced at its next
  use. Checkpoint helpers keep `no-new-privileges` and their own four capabilities.
- **W3: a replay never reads more than package names.** Each line of the list must pass the Debian-name grammar or is skipped and
  named; it runs as root in the workspace's own container (the agent's own privilege), never in a helper, never in the service.

---

## The tasks

### C0 [Sonnet]: The connector floor's compose settings, now

The floor is merged (#101) but `deploy/compose.yaml` sets neither of its settings, so on the live install `web_fetch`'s floor does
not cover the compose bridges or the host's own address. Pulled forward from E1 Task 4. **Start now; deploy with the next deploy.**

**Files:** `deploy/compose.yaml` (core: `Meshstead__Egress__FloorFromInterfaces: "true"`, `Meshstead__Egress__HostAddresses:
"${MESHSTEAD_HOST_ADDRESSES:-}"`); `README.md` (the one `.env` line, and "leave `FloorFromInterfaces` off on bare metal");
`tests/Meshstead.Sandbox.Tests/Seal/ComposeSealTests.cs` (one row).

**Test:** `the_core_runs_with_the_connector_floor_settings` (both keys present, the second taken from `MESHSTEAD_HOST_ADDRESSES`).
Mutation: drop either key → red. **Host step:** `MESHSTEAD_HOST_ADDRESSES=10.0.0.11` in the live `deploy/.env` (covered by the
owner's deploy go, as E1 Task 4's keys are). The `:-` default means a missing key never stops the stack (Admin → Sandbox already
warns when it is empty).

Commit `fix(deploy): the core runs with the connector floor's settings`.

---

### E1-5 [Sonnet rebase; Opus security review redone]: The forwarder

Built on `feat/egress-5` (b360077, 4383916: the forwarder, the content-addressed test-image tag), never pushed, its review lost.
Rebase on fresh `origin/dev`, push, and run the security review again against E1 Task 5's text. **No scope change**, except:
under W2 the forwarder runs as container root (the container's command, user `0:0`), so the review checks the 503 path and the
64-connection cap with that user. `pkill_python_does_not_stop_the_forwarder` stays (10001 cannot signal a root process at all).
**Start now.** The test-image tag fix is wanted by every sandbox task: merge this first.

---

### E1-3 [Opus, T3]: The core's egress gate (as E1 Task 3, with cuts)

As E1 Task 3 revision 3. **Cuts:**
- **The per-command byte ceilings** (`DownBytesPerCommand`, `UpBytesPerCommand`, `DownLimit`, `UpLimit` and their rows). The relay
  streams, so the core's memory does not grow with a download, and the disk is the H6 store's cap. A large model download or a
  container image pull must not be cut at 2 GiB. (Guardrail test: recoverable, own resources.)
- `internalDestinations` stays a parameter (empty), as revision 3 says; nothing reads the HA-first list in milestone 1.

**Default on:** `IEgressPolicySource` reads `OrgOn` as `!Organization.WorkspaceNetworkOff` (see E1-8), so an org stored before
the field is on. `a_private_chat_is_allowed_and_a_shared_room_is_not_whatever_the_key` and every other (S) row of E1 Task 3 stay.

**Start now.**

---

### E1-4 [Opus, T3]: The sandbox's sockets and parser, compose and the host step (as E1 Task 4, with cuts)

As E1 Task 4, after E1-3. **Cuts:** the sandbox's second `AttemptCap` copy (the core's cap, checked before any work, is the one
kept; the sandbox only frames and forwards: one primitive); C0's two settings are already done. Kept: the folder checks, the
107-byte path limit, `/status` warnings, compose's egress keys and log rotation, the README.

**Host step** (covered by the owner's deploy go; the folder and keys are harmless if left behind): as the sandbox user,
`install -d -m 0700 /home/meshstead-sandbox/.local/share/meshstead/egress` (inside the H6 store's parent is fine, not under
`/run/user`); `MESHSTEAD_EGRESS_TOKEN` (32+ random characters) and `MESHSTEAD_EGRESS_DIR` in the live `deploy/.env`.

---

### W1 [Sonnet; Opus review]: The one image

**Start now** (rebases on E1-5's Dockerfile change, whichever merges first).

**Files:** `deploy/sandbox-runtime.Dockerfile`; `deploy/workspace/` (new: `sudoers-agent`, `apt-proxy.conf`, `npmrc`,
`record-packages`, `replay-packages`, `policy-rc.d`); `README.md` (the image section: size, the rebuild); the two test build
contexts (`PodmanFixture.cs`, `SandboxEndToEndTests.cs`) gain the folder. Test: Sandbox `Seal/RuntimeImageTests.cs` (new).

**Contents:**
- **Toolchains, pinned:** the .NET 10 SDK copied from `mcr.microsoft.com/dotnet/sdk:10.0` (by digest), `uv` from
  `ghcr.io/astral-sh/uv` (by digest), pnpm by exact version through npm, mise as a pinned release binary checked against its
  published SHA-256 (no `curl | sh`, dev `:177`), and from Debian: `build-essential ripgrep sqlite3 socat unzip xz-utils less file
  sudo ca-certificates`. Base images by digest.
- **sudo:** `/etc/sudoers.d/agent` (root, 0440): `agent ALL=(ALL) NOPASSWD: ALL` and
  `Defaults env_keep += "HTTP_PROXY HTTPS_PROXY http_proxy https_proxy NO_PROXY no_proxy NODE_USE_ENV_PROXY"`. Without
  `env_keep`, `sudo` drops the proxy variables, which is harmless (nothing leaves without the proxy) but makes `sudo curl` fail.
- **apt:** every `URIs:` line of `debian.sources` rewritten to `https://` (after `ca-certificates`), so apt needs only `CONNECT` to
  443 (E1 M1) and E1 Task 12 is not needed; `/etc/apt/apt.conf.d/95meshstead-proxy` sets `Acquire::http::Proxy` and
  `Acquire::https::Proxy` to `http://127.0.0.1:3128`, so `sudo apt …` works whatever the environment; `/usr/sbin/policy-rc.d`
  exits 101, so an install starts no service.
- **The list:** a dpkg `Post-Invoke` hook (`record-packages`, the spike's, with `chown 10001:10001` on the file it writes) keeps
  `/workspace/.meshstead/packages.txt` = the packages marked manual beyond the image's own (`/etc/meshstead/base-packages.txt`,
  written at build). `replay-packages` (root, 0755) reads it, keeps only lines matching
  `^[a-z0-9][a-z0-9+.-]{0,98}[a-z0-9+]$`, prints the skipped lines, runs `apt-get update -q` and
  `apt-get install -y -q --no-install-recommends -- <names>`, and prints one summary line.
- **Tool settings without env files** (E1 runs `bash --noprofile --norc`): `/etc/npmrc` (`update-notifier=false`, `fund=false`),
  the image's `ENV PATH` adding `/workspace/.local/bin`, mise's shims and `~/.dotnet/tools`. Telemetry off goes in the seal's
  environment (W2).
- `LABEL meshstead.workspace-image="1"`.

**Tests (one theory, plain facts):** `RuntimeImageTests.the_image_has_its_toolchains` (rows: `dotnet --version`, `pnpm --version`,
`uv --version`, `rg --version`, `sqlite3 --version`, `gcc --version`, `mise --version`, `socat -V`, `node --version`, as 10001);
`the_apt_and_sudo_files_are_root_owned_and_strict` (sudoers 0440 and `visudo -c` passes; `/etc/apt` not writable by 10001;
every source `https://`). Mutations (sampled): leave one `http://` source; make the sudoers file 0644 (visudo refuses it).

Commit `feat(image): one workspace image: toolchains, sudo, apt over https through the proxy, and the package list`.

---

### W2 [Opus, T3]: The one profile: sudo, a writable root, no `no-new-privileges`

**Start now** (no network needed). Lands before or after E1-6; the second rebases (both edit `SealFlags.cs`).

**Step 0 (probe, in the login user's Podman, throwaway names, minutes):** on W1's image with the profile below, confirm and record:
`sudo -n true` and `sudo -i` work with the six capabilities (if sudo fails on its audit message, add `AUDIT_WRITE` and re-run);
a command's `/proc/self/status` as 10001 shows `CapEff`, `CapPrm`, `CapAmb` zero and `NoNewPrivs 0`; under `sudo`, `CapEff` is the
bounding set; Podman 5.7's inspect of `CapAdd`/`CapDrop` for this shape (DP0 recorded `CapAdd=[]` and the default set minus the
drop list).

**Files:**
- `src/Meshstead.Sandbox/SealFlags.cs`: `ContainerUser = "0:0"` (new) and `User = "10001:10001"` (unchanged, the exec user);
  `CapAdd` the six (+AUDIT_WRITE per Step 0); `ReadonlyRootfs = false`; `SecurityOptions` = the profile's option alone; the
  environment gains `DOTNET_CLI_TELEMETRY_OPTOUT=1` and `DOTNET_NOLOGO=1`; `Difference` compares the **effective** capability set
  (what Podman reports, as Step 0 recorded) with the expected one, requires the root to be writable, and treats any spelling of
  `no-new-privileges` as a difference.
- `src/Meshstead.Sandbox/HelperFlags.cs:89`: checkpoint helpers get their own list, `["no-new-privileges", profile option]`
  (unchanged for them).
- `src/Meshstead.Sandbox/SandboxSettings.cs`: defaults `MemoryMb` 1024 → 4096, `Cpus` 1 → 2, `PidsLimit` 256 → 1024, `TmpfsMb` →
  512 (the spike's figures; a `dotnet build` or a `pnpm install` does not fit in 1 GB). Operator settings, as today.
- `README.md` (what the profile is, what root can and cannot do in it, the residual below).

**Existing tests changed knowingly** (each change named in the PR, with why):
- `Seal/SealTests.cs:163-175` `a_run_is_not_root_inside_or_out`: keeps `id -u` = 10001 and `CapEff` zero, keeps the uid-map pin;
  `CapBnd` becomes the bounding set and `NoNewPrivs` 0. Renamed `a_command_runs_as_the_agent_with_no_capabilities_until_sudo`.
- `SealTests.cs:271` (the exact `SecurityOpt` list) → the profile option alone.
- `SealTests.cs:326-332` (difference rows): "no no-new-privileges" becomes **"no-new-privileges present"** (a container *with* it
  is now the one that differs); the seccomp rows keep their shape without the `no-new-privileges` entry; new rows "read-only root",
  "an extra capability (NET_ADMIN)", "a missing capability", "user 10001 as the container user".
- `Seal/ProfileTests.cs:121`, `:208`, `:360` (exact `SecurityOpt`): the profile option alone. `:345-347` (mount refused) stays.
- `Seal/LifecycleTests.cs:228-238` (containers made by hand with older options): rebuilt without `no-new-privileges`, plus one row
  with it (replaced).
- `Seal/ProfileWorkloadTests.cs:88`, `:246-255`: the workload shapes become the one profile; the "D1 install exec" shape is deleted.
- `Seal/CheckpointTests.cs:598`: **unchanged** (helpers keep `no-new-privileges`).
- `Seal/ComposeSealTests.cs:198` `the_sandbox_cannot_gain_privileges`: **unchanged** (that is the sandbox *service's* own
  container in compose, which keeps `no-new-privileges:true`).

**New rows (floors, full proofs):**
- **(S)** `sudo_gives_root_inside_and_nothing_outside_the_bounding_set` (`sudo id -u` = 0; `sudo grep CapEff` = the bounding set;
  `sudo capsh --print` or `/proc` shows no `SYS_ADMIN`, `NET_ADMIN`, `NET_RAW`, `SYS_PTRACE`, `MKNOD`).
- **(S)** `root_still_cannot_make_a_namespace_mount_or_interface` (as root: `unshare -U true`, `mount -t tmpfs`, `ip link add`
  each refused; control: the same under `seccomp=unconfined` in a hand-made container shows the profile is what refuses mount).
- **(S)** `root_with_the_proxy_unset_reaches_nothing` (as root, `env -u` every proxy variable: a raw `connect()` to 1.1.1.1:443
  is `ENETUNREACH`; only `lo` exists).
- **(S)** `root_cannot_write_the_egress_folder_or_see_the_host` (after E1-6: `/run/meshstead` is `EROFS` as root; `/proc/1/root`
  shows the container's own root). Before E1-6 merges, the row asserts only the host half.
- `apt_and_dpkg_run_under_sudo_in_a_writable_root` (a local `.deb` the test builds, installed with `sudo dpkg -i`; no network
  needed).

**Mutations (S):** keep `no-new-privileges` → `sudo_gives_root…` red; add `NET_ADMIN` → the interface row red; compare
`CapAdd` literally instead of the effective set → the seal replaces the container on every command (a two-consecutive-commands
row, the spike's bug) red; drop the profile option → the mount row red; run commands without `User` (container root) →
`a_command_runs_as_the_agent…` red.

Commit `feat(sandbox): one workspace profile: the agent user with passwordless sudo, a writable root, no no-new-privileges`.

---

### E1-6 [Opus, T3]: The workspace profile's mount and the forwarder (as E1 Task 6, rebased on W2)

As E1 Task 6, after E1-4, E1-5 and W2, with W2's flag set. **One flag set for every key**: a scratch workspace (scheduled checks)
gets W2's flags and **no** socket mount, so it still has no network (the only difference between the two is the mount). Every
(S) row of E1 Task 6 stays. **Deploy:** the runtime image rebuilt as the sandbox user first (README step), W1's image included;
every container is replaced once at its next use.

---

### E1-7 [Opus]: A command's window and its Network line (as E1 Task 7, with one cut)

As E1 Task 7, after E1-3. **Cut 4:** commands do **not** set `ToolResult.FromOutside` in milestone 1. Network is open only in
private chats, where an outside-content mark leads only to cards for the owner's own skills and jobs (friction the owner can
recover from: delete the skill). The signal comes back with E1 Task 13, when shared rooms can have network. Deleted with it:
`an_allowed_connection_reaches_the_stored_step_as_outside`, `a_turn_that_curled_a_page_gets_the_skill_save_gate`,
`a_turn_whose_command_reached_the_internet_cannot_save_a_job`. Kept: the window opens and closes however the command ends (S),
the Network line always last (S), `python3 -P`.

---

### E1-8 [Opus]: The org switch, default on (as E1 Task 8, inverted)

As E1 Task 8 revision 3, after E1-3, with the default inverted (owner, 2026-11-18): the stored field is
`Organization.WorkspaceNetworkOff` (false = on), so every org, new or stored before the field, is on. `PUT
/api/admin/workspace-network {on}` by an admin writes `WorkspaceNetworkOn` / `WorkspaceNetworkOff` audit rows; off cascades
`WorkspaceNetworkTurnedOff` on the `egress` queue and cuts every open relay.

**Tests as Bobcat specs** (`docs/testing.md`): `an_org_has_workspace_network_until_an_admin_turns_it_off`;
**(S)** `turning_workspace_network_off_cuts_every_open_relay_and_refuses_the_next_connection`; **(S)**
`a_member_cannot_turn_workspace_network_off_or_on`; `turning_it_on_or_off_leaves_one_audit_row_naming_the_admin`. The route
table pins (`WireSurfaceTests`, `EndpointAuthorizationTests`, `NotBodyTests`) gain one route relative to the branch's base.
Mutations: don't cascade → the cut spec red; read an unset field as off → the first spec red.

### E1-9 [Sonnet]: The switch on Admin → Sandbox

As E1 Task 9, plain: "Workspace network: On (since {date}, by {name})" or "Off", one button, no acknowledgement checkbox, no
passkey. Off-the-critical-path; a stack without it is controlled through the API.

---

### W3 [Opus]: The package list is replayed when a container is made again

After W1 and W2; its useful half needs E1-6 and E1-7 (network in the first command's window).

**Files:** `src/Meshstead.Sandbox/WorkspaceContainers.cs` (after creating and starting a `p-` or `r-` container whose volume holds a
non-empty `/workspace/.meshstead/packages.txt`, one root exec of `/usr/local/libexec/meshstead/replay-packages`, bounded to 180 s
or what is left of the request); `src/Meshstead.SandboxProtocol/SandboxContracts.cs` (`RunResult.Replay`: packages reinstalled,
skipped lines, seconds, failed: yes or no); `src/Meshstead.Tools/Sandbox/CommandRun.cs` (`Describe`: one line before the undo
note, Copy). Test: Sandbox `Seal/PackageReplayTests.cs`; Core `CommandRunTests` (the line).

**Rows:** `a_new_container_reinstalls_the_listed_packages_before_the_command` (a local `.deb` served by the test's loopback
archive through a fake core); `a_line_that_is_not_a_package_name_is_skipped_and_named` (`-o APT::X=y`, `./x.deb`);
`a_replay_that_fails_is_said_in_the_result_and_the_command_still_runs`; `a_container_that_already_existed_replays_nothing`.
Mutations (sampled): replay on every command → the last row red; drop the grammar → the skipped row red.

Not a floor: the list is the agent's, and the replay runs at the agent's own privilege (root via sudo) in its own container.

Commit `feat(sandbox): a workspace's packages are installed again when its container is made again`.

---

### W4 [Opus, T3: concurrency] (first to cut if late): The idle reap stops, it does not remove

After E1-6 (it edits the reaper E1-6 touches).

**Behaviour:** for `p-` and `r-` keys the idle reap **stops** the container; `EnsureLockedAsync` **starts** a stopped container
whose seal matches (it replaces one that does not); the start-up orphan pass stops workspace containers and removes helpers;
delete, restore (`PreemptAsync`) and a seal mismatch still remove. Scratch keys are removed as today. The egress socket of a
stopped container stays (cheap; it is closed when the container is removed). A stopped container holds no memory.

**Rows:** **(S)** `a_stopped_container_keeps_its_installed_package_and_starts_on_the_next_command`; **(S)**
`a_stopped_container_that_differs_from_the_seal_is_replaced_not_started`; `the_service_start_stops_workspaces_and_removes_helpers`;
`a_restore_still_removes_the_container` (the undo path relies on it). Mutations: start a mismatching container → its row red;
remove on idle → the first row red.

Commit `feat(sandbox): an idle workspace is stopped, not removed, so what was installed stays`.

---

### W5 [Pi candidate; Opus review]: The prompt and the README (E1 Task 10 folded in)

**Files:** `src/Meshstead.Agent/Turns/PlatformPrompt.cs` (the workspace block, Copy); `tests/Meshstead.Core.Tests/PlatformPromptTests.cs`
(the one pin); `README.md` ("The workspace": network, sudo, the toolchains, the package list, what persists). One cache miss.
Deploy with E1-8.

---

### W6 [Opus]: The milestone test (E1 Task 11a, widened)

After E1-6, E1-7 and W2 (W3 for its last row). Changes no production code. **File:** `tests/Meshstead.Web.Tests/Seal/WorkspaceEndToEndTests.cs`
(E1 Task 11a's setup: `RealSandbox`, the real `EgressListener`, a fake policy source, the strict resolver, loopback HTTPS upstreams
under a test CA).

**Rows:**
- **(S)** `a_private_workspace_can_pip_install_through_the_guard` (E1 11a's row). Control: the switch off → refused, the line
  says why.
- **(S)** `a_private_workspace_can_sudo_apt_install_through_the_guard` (the loopback archive behind a test source; the next command
  runs the package's binary as the agent).
- **(S)** `the_same_in_a_shared_room_is_refused` (a `p-` key, a shared room).
- **(S)** `a_networked_run_cannot_reach_internal_targets_through_the_proxy` (sampled from E1 Task 3's names), **as root**.
- **(S)** `the_workspace_never_sees_the_egress_token` (also under `sudo env`).
- `a_dev_server_started_in_one_command_answers_in_the_next` (`python3 -m http.server 8000 &`, then `curl -s localhost:8000`;
  `NO_PROXY` keeps it local).
- `packages_survive_a_new_container` (with W3).

Mutations: leave the forwarder out → the pip row red; let the policy read on → the control red; give the gate an allow set with
`10.0.0.11` → the internal-targets row red.

---

### L1 [Opus, live, owner go]: The live smoke and the load check, on a throwaway stack

After W6. E1 Task 16 plus the H5 load half, on a **throwaway stack** (its own prefix, ports and sandbox user store; never the running
install), gated by `MESHSTEAD_TEST_NETWORK=1`. Script and report in the PR:
- `git clone --depth 1 https://github.com/…`; `npm install express@4.21.2`; `pnpm install` in a small project; `uv pip install
  requests`; `dotnet new console && dotnet restore && dotnet build`; `sudo apt update && sudo apt install -y ffmpeg`, then
  `ffmpeg -version`; `npm run dev &` in a Vite template, then `curl localhost:5173` in the next command. Each: time, exit code,
  the Network line.
- **H5:** a 1 GB download through the relay, and 500 parallel connections across eight workspaces: the core's memory, CPU, and a
  chat's reply latency during both. If the core does not hold, the attempt and open-connection caps are lowered before deploy.

---

## E1 tasks: needed, cut, deferred

| E1 task | Milestone 1 | Note |
|---|---|---|
| 1 Connector floor | **merged** (#101) | Compose settings pulled forward as C0 |
| 2 Step-up | deleted (E1 rev 3) | |
| 3 Core gate | **needed** | Cut: per-command byte ceilings |
| 4 Sockets, parser, compose, host step | **needed** | Cut: the sandbox's second attempt cap |
| 5 Forwarder | **needed** | Built; rebase and the security review redone |
| 6 Workspace profile and seal | **needed** | Rebased on W2: one flag set, scratch without the mount |
| 7 Windows and Network line | **needed** | Cut: `FromOutside` from commands (back with Task 13) |
| 8 Org switch | **needed**, inverted | Default on; plain on/off; audit rows |
| 9 Admin card | wanted, off the critical path | |
| 10 Prompt head | folded into W5 | |
| 11a Milestone test | folded into W6 | |
| 12 Plain HTTP, ports | **deferred** | apt moved to https (W1); revisit on the first real need |
| 13 Room switch | **deferred** | Shared rooms stay off |
| 14 Footer | **deferred** | The model has the Network line |
| 15 Invisible characters | **deferred** | |
| 16 Real registries | folded into L1 | |

## Undo M1 and milestone 1

- **No undo M1 task is a prerequisite.** Task 4's floor was E1's condition for turning the switch on "until H6 or the floor";
  H6 is done, so it gates nothing here.
- **Shared files with undo M1** (merge order, whoever lands second rebases): `SandboxContracts.cs` (undo Tasks 1, 4; W3),
  `PodmanSandboxRunner.cs` (undo 1, 4; E1-4, E1-6), `CommandRun.cs` (undo 1, 4, 7; E1-7, W3), `WorkspaceContainers.cs` (undo none;
  E1-6, W3, W4). `SandboxProtocol.Current`: undo M1 owns 3; the first of this plan's contract changes (W3) takes the next free number.
- **How undo plays:** an undo point is a snapshot of `/workspace`, taken by a root helper, so files `sudo` made there are kept and
  put back with their owners. A restore removes the container (W4 keeps that), so the next container replays the list as it was
  restored: undoing a turn takes away the packages it installed, and anything root planted outside `/workspace` (a changed
  `/usr/local/bin/git`, say) goes with the old container. Undo's existing limits (the tar size cutoff until restic) are unchanged.

## The volume and ownership story

Unchanged: the volume is owned by 10001 and every command runs as 10001, so files land as 10001. Files made with `sudo` inside
`/workspace` are owned by container root (on the host, the sandbox account). The checkpoint helper (root) reads and restores
them. The zip, export and fingerprint run as 10001: a root-owned file the agent made unreadable is left out of a zip or an
export, which the README says, with the fix (`sudo chown -R agent /workspace`). The dpkg hook writes its list as 10001.

## Host steps

| Step | Who |
|---|---|
| `MESHSTEAD_HOST_ADDRESSES=10.0.0.11` in the live `.env` (C0) | Covered by the owner's deploy go |
| The egress folder (sandbox user, 0700, persistent) and `MESHSTEAD_EGRESS_TOKEN`, `MESHSTEAD_EGRESS_DIR` (E1-4) | Covered by the owner's deploy go (recorded when E1 was planned) |
| Rebuild the runtime image as the sandbox user (W1, before E1-6's deploy): about 1.6 GB, inside the H6 store | Deploy routine |
| L1: a throwaway stack on APPSVR2 with internet, and its load half | **Owner go** |
| H6 | Done (2026-11-17) |
| Nothing else: no H2, H3, quota helper, nomap | |

## Lanes, dependency graph and critical path (four streams)

```
Lane A (critical):  E1-3 ──► E1-4 ──► E1-6 ──► W6 ──► deploy ──► L1
                       │                ▲   ▲
Lane B:   C0, E1-5 ────┼────────────────┘   │
                       └──► E1-7 ───────────┤ ──► E1-8 ──► E1-9
Lane C:   W1 ──► W2 ────────────────────────┘ ──► W3
Lane D:   W5 (any time; deploys with E1-8)       W4 (after E1-6)
```

- **Critical path:** E1-3 → E1-4 → E1-6 → W6 → deploy. E1-6 also waits for E1-5 and W2; W6 also waits for E1-7.
- **Start today (four streams):** E1-3 (Opus), W2 (Opus; W1 in the same stream first, or in stream 4), E1-5 rebase and review, C0.

## Dates (build and review time only)

| Task | Days (build + Opus review + one fix) |
|---|---|
| C0 | 0.25 |
| E1-5 rebase + review | 0.5 |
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

- **Earliest, every task in one review round:** E1-3 merges 11-19 evening; E1-4 and E1-7 on 11-20; E1-6 on 11-21; W6 on 11-21 to
  11-22; deploy and L1 on **2026-11-22**.
- **Realistic** (one extra fix round on two of the T3 tasks, as E1 Task 1 and the undo tasks needed): **2026-11-24**.
- W3 and W4 land beside E1-6 and W6 and do not move the date; if they slip, milestone 1 ships without them (W4: packages are
  replayed after five idle minutes instead of kept; W3: a new container lacks them until the agent reinstalls).

## Decided in this plan (defaults; the owner can override)

1. **Container user `0:0`, commands as 10001.** The agent holds no capability until `sudo`, which matches "a normal user with
   sudo"; DP0 showed that a 10001 container with added capabilities would give them to every agent process instead.
2. **Scratch containers share the flag set**; only the socket mount differs, so a scheduled check still has no network.
3. **apt over https** through an apt proxy setting in the image: E1 Task 12 is not needed for milestone 1.
4. **Byte ceilings cut** (E1-3) and **one attempt cap** (the core's, E1-4).
5. **No outside-content signal from commands** until shared rooms can have network (Cut 4).
6. **Limits raised to the spike's figures** (4 GB, 2 CPUs, 1024 pids, 512 MB `/tmp`), as operator settings.
7. **Idle stop instead of removal** (W4), cut first if late.
8. **The replay reads names only** and runs at the agent's own privilege in its own container.
9. **Telemetry off by default** (`DOTNET_CLI_TELEMETRY_OPTOUT`), since it would send data out through the owner's guard.

## What can be deleted

From the earlier plans, before they are built:
- The D1 plan whole: `install_packages`, the package helper, the image tags, `WorkspacePackages`, its undo task (PR #94 closed).
- The dev profile, dev image, "Turn on dev", `control.sock` in this milestone, the shims (sudo is real), the runtime self-check
  (C6.1: root is granted on purpose now), the 10001-writable-directory image fix, the limit tunables as a UI.
- From E1: Task 2 (already), the byte ceilings, the sandbox's attempt cap, Tasks 12-15 from this milestone, the three
  `FromOutside` rows, Task 11a as its own task.
- `ProfileWorkloadTests`' "D1 install exec" shape.

Candidates the review should weigh:
- **W4** (idle stop): W3's replay alone keeps correctness; W4 buys speed.
- **E1-9** (the admin card): the switch works through the API, default on.
- **W3's 180 s bound and its `Replay` contract field**: a replay could instead print into the command's output; the field stays so
  the line comes from the service, not from text a command could fake.

## Risks

1. **Container root is the sandbox account on the host.** An escape from a container (a kernel or runtime bug) as root lands as
   the unprivileged sandbox account, which owns the Podman socket and **every** workspace's volume, other people's included. As
   10001 it would have landed on a sub-uid that owns nothing (dev design, "what the spike taught"). Kept between: D0's seccomp
   (no user namespaces, `io_uring`, `bpf`, `keyctl`, mounts), no `SYS_ADMIN`/`NET_ADMIN`/`NET_RAW`/`SYS_PTRACE`, a six-capability
   bounding set, no network interface, no host mount but the volume and the read-only socket folder. The next step that narrows
   it is `--userns=nomap` (the multi-team tier's nomap step, with its own probes). See Q1.
2. **Root can make in-container readings lie** (the cached free-space reading, the fingerprint, zips), as a 10001 process already
   could; containment never rested on them (undo M1's accepted limit). Root can also fill the H6 store's 100 GB for everyone;
   per-workspace quotas wait for the multi-team tier's root quota helper.
3. **The core carries every byte** with the ceilings cut; L1's load half measures it before the deploy goes live.
4. **The image grows to about 1.6 GB**; a first test build on a worktree takes minutes, and each runtime rebuild replaces every
   container once (W3 replays their packages).
5. **Date:** E1-3 is the largest task and is on the critical path; it has not started.

## Open questions for the owner

- **Q1. Sudo-root in every org's workspaces.** On an install where several people have workspaces, a container escape by one
  person's agent reaches the others' workspaces (Risk 1). Default: accept for every install now, say it in the README, and plan
  `--userns=nomap` next. Or: keep sudo, and make nomap part of this milestone (adds its probes, about two days).
- **Q2. The `curl … | sh` card in private chats.** It stays a hardline danger (egress §4). Installers that agents now use often
  (mise, rustup, bun) hit it. Default: keep the card. Or: drop it in private workspaces, where undo, backups and the guard are the
  recovery.

## Contradictions with other documents

1. **E1 revision 3** has the switch off on a new install and after the upgrade, and the live switch off "until H6 or the floor";
   the owner's direction is on by default. E1-8 inverts the field; H6 is done.
2. **Dev design owner decision 1** ("the agent is never root", the spike's first lesson) and **recon C6.1** (a `0:0` container
   with the agent unprivileged, `no-new-privileges` kept) are reversed by the owner's sudo decision.
3. **Dev design's "the sealed scratch profile is unchanged"** and its anti-goal "weakening the sealed scratch profile": scratch
   containers get the one flag set (no network still).
4. **Dev design's anti-goal "agent-writable state that a privileged step later trusts"** (the `packages.txt` hole): the replay reads
   the agent's list as root, which is safe only because the agent has root already; it runs in the agent's own container.
5. **E1 Task 7's binding point and slice 2's plan** ("E1 supplies the signal"): commands set no `FromOutside` in milestone 1.
6. **E1 Task 3's byte ceilings and E1 Task 4's sandbox attempt cap**: cut here.
7. **E1 Task 5 runs the forwarder as 10001**: under W2 it runs as container root.
8. **The reconciliation, its review and the D1 plan** (dev tiers, dev switch, dev image, `control.sock` from D1, the package-layer
   build, the D1-D6 order) are superseded for the single-host tier by "one workspace". Their edits to the dev design and the
   undo spec (recon `:882`, still not made) should be made once, against this plan, in one docs PR.
9. **Egress §4's prompt head** ("You can't install system packages") and §7's "no Limited level" stay true; the first changes in W5.
10. **The HA-first plan's internal destinations** are not used by workspace egress in milestone 1 (`Decide`'s set stays empty).

## What was not verified

- No code was built or run for this plan; W2's Step 0 has not run (sudo with six capabilities, AUDIT_WRITE, Podman's report of the
  capability sets for this shape).
- That every toolchain honours the proxy variables (npm, pnpm, uv, NuGet, mise, git): L1 checks; E1's verify item 5 named npm.
- The image size (the spike's figure, about 1.6 GB) and its build time.
- That a 4 GB limit is enough for `dotnet build` of a mid-size solution.
- Hindsight was not searched.
