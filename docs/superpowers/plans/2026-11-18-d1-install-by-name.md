# Dev Workspaces D1, Debian Packages Installed by Name Through the Guard: Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: superpowers:subagent-driven-development (or superpowers:executing-plans). Steps use checkbox (`- [ ]`) syntax. Paste Block 1 of `/home/jeff/source/porchlight/.superpowers/briefs/idiom-gate.md` into every implementer brief for a task that touches Wolverine, Marten or Wolverine.HTTP code (T4, T6), and Block 2 into every review prompt for those tasks. The gate does not apply to `src/Meshstead.Sandbox` (no Wolverine or Marten there: a minimal API over Docker.DotNet).

**Revision 1**, read on `origin/dev` **cf22a3e**. Not reviewed yet: it goes to a Fable plan review first.

**Goal:** An agent that an admin has given the `install_packages` tool can add a Debian package by name (`ffmpeg`,
`imagemagick`, `sqlite3`) to its workspace. The packages come from Debian's signed archive, through the core's egress guard,
and are there in every later command, in every later container, with no replay. The agent never runs as root, and root never
runs in a container the agent runs in.

**What D1 is, in one paragraph.** The install is a build, not a live change. The sandbox makes a short-lived *package helper*
from the runtime image, with no workspace mounted, gives it the workspace's own egress socket, runs `apt-get install` in it as
root with a fixed argv and environment, checks that each name is installed, and commits the helper as an image keyed by the
base image and the sorted package set. The workspace's container is then made from that image at its next use, with exactly
the E1 workspace profile it has today: user 10001, every capability dropped, read-only root, no network. The core owns the
set (one document per workspace) and sends it with every command; the engine holds one tag per workspace as a cache of which
image that is.

**Scope boundary.**
- **D1 is:** Debian packages from the archive the runtime image already names, by name, through E1's guard, wherever E1 lets
  that workspace's commands reach the internet (in E1 M1: private chats; from E1 Task 13: shared rooms an admin turned on).
  The set survives container replacement, an idle reap, a sandbox restart and an upgrade that keeps the runtime image. The
  undo of a turn that installed takes its packages away again (milestone D1-M2).
- **D1 is not:** pip, npm, NuGet or git (they already work as 10001 through E1, egress Task 11a); declared servers and service
  templates (D3); previews (D4); shared layers and collection with a grace (D5); the soft disk cap, the footprint line and the
  admin workspace list (D6); restic and undo at dev scale (D2); a read-only TLS proxy, write egress, quotas, nomap, the drift
  report (W1-W5). Also not: package removal by tool (undo is the way back), versions (`=1.2`), other archives, PPAs, local
  `.deb` files, and the habitual `apt-get install` inside a command (Open question Q1).

**The lanes:**
- **D1-M1, installs** (usable): T1 → T2 → T0 → T3a → T3b, T4, T5, then T7. It needs E1 M1 and the dial lane deployed, undo M1
  Task 4 (the floor), and the owner's act of turning workspace network on.
- **D1-M2, undo takes packages away:** T6, after undo M1 Task 7 (the strict order on `CheckpointStore.cs`). Until it ships, an
  install's result says that undo does not remove packages yet (Copy), so no undo is silently partial.

**Evidence:**
- **Sources.**
  - Dev design `docs/superpowers/specs/2026-11-12-dev-workspaces-design.md` ("dev"): component 2 (installs by name, `:129-158`),
    component 3 (layers, `:160-191`), the anti-goals (`:52-57`), the spike's lessons (`:70-96`).
  - Reconciliation `docs/superpowers/specs/2026-11-17-dev-workspaces-reconciliation.md` ("recon") and its review 1: C3.1 (the
    core owns the set, `:113-118`), C3.2 (helpers on the base image), C4.1 (one floor, `:137-141`), C4.6 (no package-set cap),
    C6.1 (the two exec shapes, `:204-229`), C9 (a layer is built in a sealed helper, never committed from an agent's container,
    `:319-326`), C10, §2's D1 row (`:368`), the host table (`:411-420`), DP0 and DP8 (`:481-550`, `:781-801`).
  - Egress spec `docs/superpowers/specs/2026-11-16-sandbox-egress-design.md` revision 3 ("egress") and the E1 plan
    `docs/superpowers/plans/2026-11-18-egress-e1.md` ("E1"): the binding points (`:208-254`), Tasks 3-7, 10, 11a, 13, the Copy
    table (`:1013-1034`), Decided 3 (no allowlist), 6 (registries get no special case), 17 (one core).
  - Undo M1 plan `docs/superpowers/plans/2026-11-18-undo-m1.md` ("undo M1"): Task 4 (the floor, `f_bavail`, 507), its shared
    files (`:167-184`) and its strict order on `CheckpointStore.cs`.
  - D0 plan `docs/superpowers/plans/2026-11-17-d0-seccomp-profile.md` (merged, deployed): one embedded profile on every container
    and helper, by `ProfileFile`.
  - Probe results `docs/superpowers/specs/2026-11-18-dev-workspaces-probe-results-h1-h3.md`: rootless Podman cannot set a quota,
    gVisor is out. Neither changes D1.
- **Read on `origin/dev` cf22a3e** (fresh worktree; the main checkout is stale):
  - `deploy/sandbox-runtime.Dockerfile`: `debian:trixie-slim`; apt's sources are the base image's, which use `http://`;
    `ca-certificates` is installed; no ENV but the base's; `USER 10001:10001`.
  - `SealFlags.cs:53` (`Image = settings.Image`) and `:96` (`config.Image != settings.Image`): the seal compares the image by
    **name**, so a rebuilt image under the same name, or a retagged one, is never seen as a difference today.
  - `WorkspaceContainers.cs:369-412` (`EnsureLockedAsync`): a container that differs from the seal is replaced when nothing is
    in flight, and with commands in flight nothing new starts in it ("replaced once its commands have ended"). `:73-100`
    (`ExclusiveAsync`), `:107-140` (`PreemptAsync`), the per-key `Container` and `Exclusive` semaphores (`:468-470`).
  - `HelperFlags.cs`: checkpoint helpers run as `0:0` with four capabilities, through `seal.Profile` (D0).
  - `SandboxApi.cs:43-68`: thirteen routes; `SandboxApiTests.cs:1185` (`AllRoutes`) pins every route behind the token.
  - `SandboxContracts.cs:44` (`RunRequest`), `:61` (`RunResult`), `:93` (`SandboxProtocol.Current = 2`; undo M1 takes 3, E1 4 if
    it bumps).
  - `CommandRun.cs:132-165` (`RunAsync`: guest, taint, note change, sandbox, note call ended, visibility) and `:174-188`
    (`Describe`, the undo note last).
  - `Workspaces.cs:52-54` and `ListStore.cs:38-39`: a turn whose audience is one person runs in that person's `p-` workspace
    (per person per agent); otherwise the room's `r-` workspace.
  - `Room.cs:45-52`: a private chat is a `RoomKind.Private` room, one per (person, agent).
  - `ToolsServices.cs:70-85`: the sandbox tools are registered only when a sandbox is configured. Agents are offered only the
    tools on their own list (`IToolCatalog.For`), plus `AlwaysOffered`.
  - `TerminalTool.cs:26-31`: `Workspaces.GuardAsync`, then the danger check. An ordinary command gets no card.
  - `PlatformPrompt.cs:160-163`: the workspace block's last sentence, "you can't install system packages".
  - `DeleteRoomHandler.cs:76-77` and `DeleteThreadHandler.cs:90-91`: a workspace's per-workspace document (`WorkspaceTaint`) and
    its checkpoint records are deleted with it. `Program.cs:220-223`: both have optimistic concurrency.
  - `WireSurfaceTests.cs:135`: 88 routes. `NotBodyTests.cs:109`: 55 loaders.
- **Not searched:** Hindsight (its tools were not available in this session).

**Architecture:**
- **One primitive: build the image for a set.** `PackageBuilds.BuildAsync(key, names)` is the only code that installs
  anything. An install calls it with the set plus the new names. Nothing installs into a running container.
- **The package helper** is the one new container shape. Made through `ProfileFile.CreateContainerAsync` (D0's profile), from
  the configured runtime image, user `0:0`, the six capabilities apt needs (CHOWN, DAC_OVERRIDE, FOWNER, FSETID, SETUID,
  SETGID), no-new-privileges, `--network none`, writable root, a tmpfs `/tmp`, the workspace's limits. Its only mount is the
  workspace's own egress folder, read-only at `/run/meshstead` (E1 Task 4's `HostFolder(key)`). Its command is E1's forwarder.
  It never mounts the workspace volume, so nothing an agent wrote can reach it.
- **The install exec** (recon C6.1's install shape, now only in the helper): user `0:0`, given as a required argument, an
  explicit environment that replaces the container's, working directory `/`, fixed argv. Steps, each its own exec:
  `apt-get update`, `apt-get install -y --no-install-recommends -- <names>`, `dpkg-query` for each name, `apt-get clean`,
  removal of the package lists. Then the helper is stopped and committed, and always removed.
- **Images.** `localhost/<prefix>-packages:<hash>`, where the hash is SHA-256 of the base image's id and the sorted names; it
  carries labels for the base id, the hash and the names. `localhost/<prefix>-workspace:<key>` is a tag on the image a
  workspace's container is made from. No tag means the base image.
- **The seal compares image ids.** A workspace's expected image is its tag's image when that image was built from the current
  base, otherwise the base. A container made from anything else is replaced at its next use by today's rule.
- **The core is the truth, the tag is a cache.** Every run carries the workspace's set. The sandbox moves the tag to the
  image for that set when it exists; when it does not, the command runs on the base and its result names the missing
  packages (dev's "loud failure", never only a log line). Non-run calls (files, usage, zip) use the tag as it is.
- **The network is E1's, unchanged.** The core opens a window for the workspace before the install call and closes it after,
  as E1 Task 7 does for a command; the helper's connections arrive on the workspace's socket and are decided by
  `EgressDecision.Decide`. No allowlist, no new rule, no new socket.
- **Collection.** A packages image that no workspace tag refers to, older than a grace (ten minutes), is removed after each
  tag change and at start. That is all the collection D1 has.

**Concept count.** Added: one tool, one document, one sandbox route, one helper shape, two image names. Removed from the
reconciliation's D1 row: the dev profile, the dev room switch, the dev image, `control.sock`, the shims, the agent-container
root exec and its self-check, writable root for agent containers, the limit tunables (see "What can be deleted").

**Tech Stack:** .NET 10, WolverineFx 6.64.0, Marten 9.59.0, Docker.DotNet against rootless Podman 5.7; xunit.v3 + Shouldly +
Alba on real Postgres; Debian trixie's apt 3.x and dpkg in the runtime image.

## Global Constraints

- **Branches.** Each task gets a worktree under `/home/jeff/source/porchlight-wt/` from a freshly fetched `origin/dev`, made
  once its dependencies have merged. Branch `feat/d1-<n>`; the PR goes to `dev`. Never stack branches, never push `dev` or
  `main`, never merge without the review.
- **Deploy order** (binding on merges, since other streams deploy `dev` freely):
  1. T1 and T2 may merge at any time; T2's image change ships inert (nothing installs until T3a).
  2. **Before T3a is deployed:** the runtime image rebuilt as the sandbox user with T2's changes (the README step E1 Task 6
     already adds). T3a's `/status` warns when the configured image lacks T2's label, and an install says so.
  3. T3b changes the seal's image check to ids: every running container is compared once against its expected image, and
     one made from an image rebuilt under the same name is replaced at its next use. Say so in the PR.
  4. T4 and T5 deploy together: the prompt sentence must not reach a model before the tool exists.
  5. Nothing in D1 opens anything by itself: no agent has `install_packages` until an admin adds it, and no install reaches
     the archive until the org's workspace network is on (E1 Task 8, off by default).
- **Tests first, with named mutation proofs.**
  - Watch each test fail for the stated reason before writing the code.
  - Break each guarded line: its named test goes red while its control stays green. Restore it, and list each break, its red
    test and its green control in the PR.
  - **A test that cannot fail on the bug it is named for is a finding, not a nit.** A row that passes only because something
    else protects it (another document's version, a fake that never connects) says so and tests the thing itself.
  - Rows marked **(S)** guard a floor (the host, the core, another workspace, secrets, root code an agent could steer). Rows
    marked **(D)** guard data loss. Each gets a full proof. Others are sampled.
- **No real network in automated tests.** The package archive in T3a, T3b and T7 is a loopback HTTPS server the test serves,
  with a test CA, holding one `.deb` the test builds with `dpkg-deb --build`, behind a `[trusted=yes]` source in a **test
  image derived from the runtime image** (its sources file and CA are the only differences; the install argv is production's).
  The core is E1's real `EgressListener` or, in sandbox-only rows, an in-process fake core that answers `OK` and relays to the
  loopback archive. Only T0 reaches Debian's real archive, and it is a probe, not a test.
- **Test images.** Every image a test builds is tagged by a hash of its build context (the fix E1 Task 5 makes to
  `PodmanFixture`), never a shared `:test` tag: concurrent worktrees overwrite each other's image otherwise.
- **Commands** (foreground only; never start a second copy of a run still going; check `ps` first).
  `R=/home/jeff/source/porchlight/.superpowers/remote-test.sh`.
  - One class: `$R <wt> tests/Meshstead.Sandbox.Tests --filter-class "*X*"` (likewise `Meshstead.Core.Tests`,
    `Meshstead.Web.Tests`).
  - Before every commit, the full suite of each project the task touches.
  - **Codegen** after a task that adds or changes a handler (T4, T6), on a scratch copy:
    `S=$(mktemp -d)/cg-<n>; rsync -a --delete --exclude bin --exclude obj --exclude node_modules --exclude .git <wt>/ $S/ && cd $S/src/Meshstead.Web && dotnet run -- codegen write && dotnet run -- codegen test`.
    Both exit 0; paste both codes in the PR.
  - Container rows run in the **login user's** rootless Podman on APPSVR2, `mstest-` prefix, never the sandbox user's.
- **Wolverine idiom first** (T4, T6). Read the skills before the shape: wolverine-handlers-fundamentals,
  wolverine-handlers-declarative-persistence ("Choosing how to write": the explicit-session row), marten-integration-testing.
  The new store follows `CheckpointStore`'s precedent (its own lightweight session per write, so a write commits before the
  tool's result), with `// Idiom deviation:` where it departs and the reason. The delete handlers already hold an
  `IDocumentSession` for their many deletes; D1 adds one line beside `WorkspaceTaint`'s.
- **Stored shapes.** New: one document, `WorkspacePackages` (id = workspace key, optimistic concurrency). New fields (T6):
  `WorkspaceCheckpoint.Packages`, `WorkspaceCheckpoint.PackagesBeforeUndo`. A document stored before a field reads as "no
  packages". No personal names in code, tests or comments; tests use roles ("the_asker", "a_member").
- **Logs.** A build logs one line: workspace key, package **count**, image bytes, seconds, outcome. Never the names (what a
  person installs is theirs), never apt's output.
- **Product copy.** Neutral words (org, room, person, team, admin, owner), never "household", no first person. Every new
  sentence a person or a model reads is in "Copy" below; a task may not invent another without adding it there.
- **Review.** Every task gets an Opus review: correctness, an **Idiom verdict** where the gate applies, and a "what can be
  deleted" pass. **T1, T3a, T3b, T4 and T6 also get a T3 deep review** that re-runs every (S) and (D) mutation: a name grammar
  in front of a root exec, a new container shape with root and network, the seal's image check, a new record under
  concurrency, and undo of stored state. Green CI is not review; there is no CI and none is added.
- **Who implements.** Opus for T0, T1, T3a, T3b, T4, T6, T7 (root, the seal, persistence, concurrency, the network path).
  Sonnet for T2. Pi candidate: T5 (copy and a pinned prompt test), reviewed by Opus.
- **Host.** No task runs anything as root or as the sandbox user, or touches `/srv/porchlight` outside the deploy routine.
  No task needs H2, H3 or H6.

**Shared files** (merge in task order; counts are relative to the branch's own base):
- `deploy/sandbox-runtime.Dockerfile`: E1 Task 5, then T2.
- `src/Meshstead.SandboxProtocol/SandboxContracts.cs`: undo M1 Tasks 1 and 4, E1 (if it bumps), then T1 (grammar and limits),
  T3a (`PackagesRequest`, `PackagesResult`), T3b (`RunRequest.Packages`, `RunResult.MissingPackages`). **D1 takes the next free
  `SandboxProtocol.Current`** when T3a's branch is cut (3 is undo M1's; 4 is E1's if it bumps).
- `src/Meshstead.Sandbox/SealFlags.cs`, `WorkspaceContainers.cs`: E1 Task 6, then T3a (the reaper hold), T3b (the image check).
- `src/Meshstead.Sandbox/PodmanSandboxRunner.cs`, `SandboxApi.cs`: undo M1 Tasks 1 and 4, E1 Tasks 4 and 6, then T3a, T3b.
- `src/Meshstead.Sandbox/HelperFlags.cs`: untouched (the package helper has its own flags class).
- `tests/Meshstead.Sandbox.Tests/Seal/SealLayoutTests.cs` (E1 Task 6's call-site scan): T3a adds **one** match (the package
  builder's call of `CreateContainerAsync`) to whatever the base pins.
- `tests/Meshstead.Sandbox.Tests/Api/SandboxApiTests.cs` (`AllRoutes`, `:1185`): T3a adds **one** route.
- `src/Meshstead.Tools/Sandbox/CommandRun.cs`: undo M1 Tasks 1, 4 and 7 and E1 Task 7, then T4.
- `src/Meshstead.Tools/Sandbox/ISandboxClient.cs`, `SandboxClient.cs`: undo M1 Tasks 4 and 6, then T4.
- `src/Meshstead.Tools/ToolsServices.cs`: E1 Tasks 3 and 8, then T4.
- `src/Meshstead.Web/Program.cs`: E1 Tasks 2, 3 and 8, then T4 (one schema line).
- `src/Meshstead.Web/Lifecycle/DeleteRoomHandler.cs`, `DeleteThreadHandler.cs`: T4 (one line each).
- `tests/Meshstead.Web.Tests/FakeSandbox.cs`: undo M1 Tasks 1-7, then T4, T6.
- `src/Meshstead.Agent/Turns/PlatformPrompt.cs`, `tests/Meshstead.Core.Tests/PlatformPromptTests.cs`: E1 Task 10, then T5.
- `src/Meshstead.Tools/Sandbox/CheckpointStore.cs`, `WorkspaceCheckpoint.cs`: undo M1 Tasks 1, 2, 5, 6, 7 (strictly), then T6.
- `README.md` (the sandbox section): E1 Tasks 4 and 6, undo M1 Tasks 2, 4 and 5, then T2, T3a.
- **Route tables:** D1 adds **no** web route. `WireSurfaceTests`, `EndpointAuthorizationTests`, `CallerMiddlewareTests` and
  `NotBodyTests.EndpointCount` are unchanged by D1 (pin whatever the base pins). `MessageNameTests`: D1 adds no message.

## Binding points (each binds every task it names)

- **T3a: root never runs where an agent runs, and never reads what an agent wrote.** The only root process D1 starts is the
  install exec, and only in a package helper. The helper mounts no workspace volume and no checkpoint volume; its one host
  mount is its own key's egress folder, read-only. The exec's environment is exactly the list in T3a, its working directory
  `/`, its argv fixed; the user is a required argument of the exec call (no default).
- **T3a: an image is committed only from a package helper.** Never from a workspace container. A failed, cut or timed-out
  build commits nothing and moves no tag: the workspace is as it was.
- **T1, T3a, T4: names are checked at both ends by one function.** `PackageNames.IsValid` (in `Meshstead.SandboxProtocol`) is
  called by the core before any sandbox call, and by the sandbox before any helper is made. The install argv puts `--` before
  the names, and passes them in the exact-name form if T0 item 4 finds apt reads any name inside the grammar as a pattern.
  apt's exit code is the gate; `dpkg-query` afterwards only reports versions.
- **T3a, T4: the network is E1's.** The install's connections are allowed only by `EgressDecision.Decide`, in a window the core
  opened for that workspace and room around the install call. D1 adds no host list, no rule and no socket. The sandbox code
  never compares a host, a port or an address.
- **T3a: no platform secret in the helper.** Its environment holds no token; it mounts no Podman socket; neither token is ever
  written to it. The committed image's environment, user and command are the base image's (checked, T3a), so nothing the
  helper was given is inherited by a workspace container.
- **T3b: the seal decides by image id.** A workspace container's image id must equal its expected image's id. The expected
  image is the tag's only when its base label equals the configured base image's current id.
- **T3a: an install holds its workspace.** From the first helper call to the tag move, the idle reap and the orphan reap do
  not remove that workspace's container or close its egress socket. One install per workspace at a time.
- **T4: the core is the truth.** The set is saved only after the sandbox answers `Installed` or `AlreadyThere`, with a version
  check on the document. A lost race saves nothing and says so; the next run moves the tag to whatever the document says.
- **T4: no card.** `install_packages` asks for approval exactly as an ordinary `terminal` command does: guests are refused
  (`Workspaces.GuardAsync`), and nothing else waits for a person. A job's turn runs it without waiting.
- **T6 (D): undo and redo restore the set with the files,** in the same commit as the record's stamp.

---

## D1-M1: installs

### T1 [Opus]: The name grammar and the limits

**Start now.** No dependency. Shippable alone: nothing calls it until T3a and T4.

**Files:** Create `src/Meshstead.SandboxProtocol/PackageNames.cs`. Modify `src/Meshstead.SandboxProtocol/SandboxContracts.cs`
(`SandboxLimits`: `MaxPackagesPerInstall = 20`, `MaxPackagesInSet = 200`). Test: Core `PackageNamesTests.cs` (new).

**Interfaces:**
- **`PackageNames.IsValid(string? name)`**: `^[a-z0-9][a-z0-9+.-]{0,98}[a-z0-9+]$`, ordinal, no trimming. That is Debian
  policy §5.6.1 (lowercase letters, digits, `+`, `-`, `.`; at least two characters; starts alphanumeric), with two
  narrowings: at most 100 characters, and **no trailing `-` or `.`**. A trailing `-` is apt's "remove this package" suffix
  (`apt-get install python3-` removes `python3`); a trailing `+` is apt's "install" suffix and harmless, and real names end in
  it (`g++`).
- **`PackageNames.TryMerge(IReadOnlyList<string> set, IReadOnlyList<string> asked, out IReadOnlyList<string> merged, out string error)`**:
  1 to `MaxPackagesPerInstall` names asked, each valid; the union with `set`, deduplicated and sorted ordinally, at most
  `MaxPackagesInSet`. The error is a Copy sentence. These bounds size a request and a label; they are not a quota (recon C4.6).
- **`PackageVersions.IsValid(string? v)`**: `^[0-9][A-Za-z0-9.+~:-]{0,99}$` (Debian's version characters). A version that fails
  is never shown to a model (T4).
- **`PackageSets.Hash(string baseImageId, IReadOnlyList<string> sorted)`**: lowercase hex of SHA-256 over the base id, a
  newline, and the names joined by newlines, first 32 characters.

- [ ] **Step 1: Failing tests** (`PackageNamesTests`):
  - **(S)** `hostile_names_are_refused`. Rows: `-o`, `-oAPT::Update::Pre-Invoke::=sh`, `--allow-unauthenticated`, `./x.deb`,
    `/tmp/x.deb`, `../x`, `a b`, `a\tb`, `a\nb`, `https://x.example/a.deb`, `foo=1.0`, `foo/trixie`, `foo:amd64`, `Foo`,
    `x`, `python3-`, `foo.`, `?name(foo)`, `foo*`, `""`, null, a 101-character name, a name with a non-ASCII digit, a name
    with a zero-width joiner. Control: `ffmpeg`, `g++`, `libstdc++6`, `python3.13`, `node-express`, `0ad`.
  - `merge_sorts_dedupes_and_bounds` (rows: 0 asked; 21 asked; a set of 199 plus 2; a repeat already in the set).
  - `the_hash_changes_with_the_base_and_with_the_set_and_not_with_order`.
  - **(S)** `versions_outside_debians_characters_are_refused` (rows: a newline, `<`, a space, 101 characters, a leading
    letter). Control: `7:7.1.5-0+deb13u1`, `1.7.1-1`, `2.40~rc1-1`.
- [ ] **Step 2-4:** FAIL → implement → PASS, with the full Core suite.
  **Mutation proofs:** allow a trailing `-` → `python3-` red; drop the leading-alphanumeric rule → the `-o` rows red; use
  `IgnoreCase` → `Foo` red; drop the length cap → the 101 row red; let `\s` in → the whitespace rows red; drop the
  version's leading digit → its row red.
- [ ] **Step 5: Commit** `feat(sandbox-protocol): Debian package names, checked by one function at both ends`.

**Shapes:** none (no Wolverine). **Delete:** nothing.

---

### T2 [Sonnet]: The runtime image reads Debian over https and starts no service

Needs E1 Task 5 (the shared Dockerfile). Ships inert.

**Files:** Modify `deploy/sandbox-runtime.Dockerfile`; `README.md` (the image section: rebuild after this change).
Test: Sandbox `Seal/RuntimeImageTests.cs` (new).

**Behaviour:**
- After `ca-certificates` is installed, rewrite every `URIs:` line of `/etc/apt/sources.list.d/debian.sources` from `http://`
  to `https://` (the archive and the security archive are both on `deb.debian.org`). apt then needs only E1 M1's `CONNECT`
  to port 443, not plain HTTP (E1 Task 12), and a relay in the path can neither read nor alter what apt fetches.
- Add `/usr/sbin/policy-rc.d` (root, 0755) that exits 101, so a package's maintainer script never starts a service in a
  helper (a database, a web server).
- `LABEL meshstead.packages="1"`.
- Nothing else changes: the sources stay root-owned, the agent still runs as 10001 on a read-only root.

- [ ] **Step 1: Failing tests** (`RuntimeImageTests`, on the test image):
  - **(S)** `apt_reads_only_https_sources` (every `URIs:` line in every file under `/etc/apt/sources.list.d` and
    `/etc/apt/sources.list` starts `https://`; no `[trusted=yes]` and no `allow-insecure` anywhere under `/etc/apt`).
  - **(S)** `the_apt_configuration_is_not_writable_by_10001` (`/etc/apt` and its files, `/usr/share/keyrings`,
    `/etc/apt/trusted.gpg.d`).
  - `policy_rc_d_refuses_every_service` (exit 101 for any argument).
  - `the_image_carries_the_packages_label`.
- [ ] **Step 2-4:** FAIL → implement → PASS, with the full Sandbox suite. **Mutation proofs (sampled):** leave one `http://`
  → `apt_reads_only_https_sources` red; drop the policy file → its row red.
- [ ] **Step 5: Commit** `feat(image): apt reads Debian over https, and no package starts a service`.

**Delete:** nothing.

---

### T0 [Opus, probe]: DP8 through the socket, and the apt facts T3a relies on

Needs E1 Tasks 4, 5 and 6 merged (the real socket folder shape and the forwarder), T2 merged. **No code merges.** The result is
a "Probe results" section added to this plan in its own docs PR, which T3a's brief carries.

Container-only, in the login user's rootless Podman on APPSVR2, throwaway names starting `probe-d1-`, removed afterwards
(checked: zero left). A small relay in the probe script stands in for the core: it reads the preamble, answers `OK`, and
connects to the named host on 443. It is the same class of run as recon's DP8 timing run (`:781-801`): it reaches
`deb.debian.org` from the login user's own containers, and touches no host setting and nothing of the sandbox user's.

**Reads, each with its output kept verbatim:**
1. A helper as T3a will make it (user `0:0`, the six capabilities, no-new-privileges, D0's seccomp file, network none, a
   tmpfs `/tmp`, the forwarder as its command, the key folder bound read-only) runs `apt-get update` and
   `apt-get install -y --no-install-recommends -- ffmpeg` through the forwarder. Record which of `https_proxy` in the exec's
   environment or `-o Acquire::https::Proxy=http://127.0.0.1:3128` apt honours, and that apt's `_apt` download sandbox works
   with the six capabilities. Times: update, install, commit.
2. `POST /commit` through the Docker-compatible API (as Docker.DotNet will send it), with `repo`, `tag` and the helper's
   labels: the image's `Config.Env`, `User`, `Cmd`, `Entrypoint`, `WorkingDir` and `Labels`. **Expected:** they equal the base
   image's apart from the labels, because the helper's own environment is empty and the exec's is passed per exec. If the
   compat API needs `changes` to reset any of them, record which.
3. A container in E1's exact workspace profile (10001, every capability dropped, read-only root, network none) from the
   committed image: `ffmpeg -version` works; time to start. Its `Image` in inspect is the committed image's id.
4. apt 3.x on the image: with `--simulate`, what each of `python3-`, `g++`, `python3.13`, `ffmp.g` and `lib.+` does
   (removal suffix, exact name, regular expression or refused). **If any name inside T1's grammar is read as a pattern,**
   T3a passes each name as `?exact-name(<name>)` instead, and this row records that apt accepts that form.
5. A package whose maintainer script uses `setcap` (`iputils-ping`) and one that adds a system user (`redis-server`): both
   install with the six capabilities (setcap falling back as Debian scripts do); with T2's `policy-rc.d`, `redis-server`
   is not running after the install.
6. `stat -f -c '%b %a' /` inside the helper reads the filesystem that holds the sandbox's Podman storage (overlay reports its
   upper layer's filesystem), so T3a can measure after a build.
7. `dpkg-query -W -f '${Package}\t${Version}\t${db:Status-Status}\n' -- ffmpeg nosuchpkg`: the exact output and exit code.

**If 1-3 fail:** stop. The fallback is recon's design (live install in a `0:0` dev container, C6.1, with a replay), which is a
re-plan; the coordinator tells the owner. Items 4-7 only adjust T3a's argv.

---

### T3a [Opus]: The package builder and its route

Needs T0's results, T1, T2, E1 Tasks 4 and 6, undo M1 Task 4 (the floor reader and the 507). Shippable alone: no core code calls
the route until T4.

**Files:**
- Create: `src/Meshstead.Sandbox/Packages/PackageHelperFlags.cs` (the helper's create parameters),
  `PackageArgv.cs` (each step's fixed argv and the one environment), `PackageBuilds.cs` (build, verify, commit, tag,
  collect), `PackageImages.cs` (the two image names and the three labels).
- Modify: `src/Meshstead.SandboxProtocol/SandboxContracts.cs` (`PackagesRequest`, `PackagesResult`, `PackagesOutcome`,
  `InstalledPackage`, `SandboxNames.PackagesImage`, `SandboxNames.WorkspaceImage`, the protocol number);
  `src/Meshstead.Sandbox/SandboxApi.cs` (one route); `ISandboxRunner.cs`, `PodmanSandboxRunner.cs` (`InstallAsync`, the
  `/status` label warning); `WorkspaceContainers.cs` (the install's hold; `DeleteWorkspaceAsync` removes the tag);
  `IdleReaper.cs` (start-up collection); `SandboxSettings.cs` (`PackageImageGraceMinutes = 10`); `README.md` (what an install
  makes and where).
- Test: Sandbox `Seal/PackageBuildTests.cs` (new, real Podman, the loopback archive and a fake core), `Api/SandboxApiTests.cs`
  (rows; `AllRoutes` +1), `Api/FakeRunner.cs`, `Seal/SealLayoutTests.cs` (+1 match).

**Interfaces:**
- **`POST /v1/workspaces/{key}/packages`**, body `PackagesRequest(IReadOnlyList<string> Packages, int TimeoutSeconds,
  string? Checkpoint = null)`: the **whole** set, sorted and unique (the core merges). Refused with 400, before any engine
  call: an invalid or scratch key; any name failing `PackageNames.IsValid`; a list that is empty, unsorted, repeated or over
  `MaxPackagesInSet`. Below the floor: 507, as undo M1's runs are.
- **Answer** `PackagesResult(PackagesOutcome Outcome, IReadOnlyList<InstalledPackage> Installed, int Added, long ImageBytes,
  CheckpointState Checkpoint, string? Detail)`, with `enum PackagesOutcome { Installed, AlreadyThere, AptFailed, TimedOut,
  DiskNearlyFull, ImageCantInstall }`. `Installed` lists every name of the set with its version (from `dpkg-query`, only those
  passing `PackageVersions.IsValid`; a name dpkg does not list, such as a virtual package apt satisfied with a provider, has
  no version and is shown as provided by another package). `Added` is how many packages dpkg holds now that it did not before (dependencies
  included). `Detail` is set only for `AptFailed`: the last 20 lines of apt's stderr, at most 4 KiB, with every control and
  format character but newline removed.
- **The steps, in `PackageBuilds.BuildAsync(key, names, deadline)`:**
  1. Under the key's install semaphore (new on the `Workspace` entry, one install per key). Count the install as holding the
     key (`HoldingOut`-style counter the idle reaper and `ReapOrphansAsync` respect) until step 9.
  2. When the request names a checkpoint, ensure it as a run does (`Checkpoints.EnsureAsync`), so the turn has its undo point.
  3. Floor: undo M1's gate; below it, `DiskNearlyFull`.
  4. Base image id from the configured `Image`. No `meshstead.packages` label → `ImageCantInstall`.
  5. `hash = PackageSets.Hash(baseId, names)`. If `<prefix>-packages:<hash>` exists with the base label equal to `baseId`, go to
     step 8 with `AlreadyThere`.
  6. `EgressSockets.EnsureAsync(key)` (E1 Task 4). Create the helper through `seal.Profile.CreateContainerAsync` with
     `PackageHelperFlags.For(key, hash, baseId, names)`: the runtime image; user `0:0`; `CapDrop ALL` plus the six; no-new-
     privileges; D0's seccomp option; `NetworkMode none`; **no** `ReadonlyRootfs`; a tmpfs `/tmp` (no `noexec`: nothing of the
     agent's is in it); one bind, `HostFolder(key)` read-only at `/run/meshstead`; **no volume**; `Env` empty; the forwarder's
     argv as `Cmd`; the workspace's memory, CPU and pids limits; labels `meshstead.role=packages`, the key, the hash, the base
     id, the names (space-joined). Name `<prefix>-packages-<key>-<8 random hex>`. Start it.
  7. Execs, each with `User = "0:0"` passed explicitly, `WorkingDir = "/"`, and `Env` exactly
     `PATH=/usr/sbin:/usr/bin:/sbin:/bin`, `HOME=/root`, `DEBIAN_FRONTEND=noninteractive`, `TMPDIR=/tmp`, `LANG=C.UTF-8`,
     and the proxy settings T0 item 1 chose:
     `apt-get update -q` → `apt-get install -y -q --no-install-recommends -- <names>` (or the `?exact-name` form, T0 item 4)
     → `dpkg-query` for the names (versions only) → `apt-get clean` → `find /var/lib/apt/lists -mindepth 1 -delete`. A
     non-zero exit of update or install is `AptFailed`. The deadline cuts any step
     (`TimedOut`). Then stop the helper and commit it as `<prefix>-packages:<hash>`.
  8. Under the key's `Container` semaphore: tag `<prefix>-workspace:<key>` to the image. The workspace's container is not
     touched: the seal (T3b) replaces it at its next use, when nothing is in flight.
  9. A fresh floor reading; below the floor, untag back to the previous image, remove the new one, answer `DiskNearlyFull`.
     Then collection (below). **Always**, in a `finally`: remove the helper (force), release the hold and the semaphore.
- **Collection** (`PackageBuilds.CollectAsync`): remove every `<prefix>-packages:*` image that no `<prefix>-workspace:*` tag
  refers to and that is older than `PackageImageGraceMinutes`, without force (an image a container still uses stays until the
  next pass). Runs after every tag change and once at start. The grace keeps an image another install has just committed and
  not yet tagged.
- **`DeleteWorkspaceAsync`** also removes the workspace's tag, then collects.
- **`/status`** warns (Copy) when the configured image has no `meshstead.packages` label.

- [ ] **Step 1: Failing tests** (`PackageBuildTests`, the derived test image, the fake core relaying to the loopback archive
  holding `meshstead-probe`, whose `postinst` writes its `id -u`, `pwd`, `env | sort` and the list of mounts to
  `/var/lib/meshstead-probe/ran`):
  - **(S)** `a_package_is_installed_by_name_and_is_there_in_the_next_container`. After the build, a workspace container made
    from the tag (by hand, E1's workspace flags) has `/usr/share/meshstead-probe/ok`, as 10001, on a read-only root.
  - **(S)** `the_install_ran_as_root_with_the_fixed_environment_in_a_helper_with_no_workspace`. The probe's file in the
    committed image: uid 0; cwd `/`; the environment exactly T3a's list; no mount at `/workspace` or `/checkpoints`; exactly one
    bind, at `/run/meshstead`, read-only. Control: a hand-made helper given the workspace volume shows it in the file.
  - **(S)** `the_committed_image_has_the_base_images_environment_user_and_command`. Inspect: `Env`, `User`, `Cmd`,
    `Entrypoint` and `WorkingDir` equal the base image's. A workspace container made from it passes `SealFlags.Matches` on two
    consecutive commands (the spike's capability-reporting bug, dev `:81-84`, in its image form).
  - **(S)** `a_name_the_grammar_refuses_never_reaches_a_helper` (T1's hostile rows, through the route): 400, and the count of
    containers labelled `meshstead.role=packages` stays zero throughout. Control: `meshstead-probe` creates one.
  - **(S)** `a_failed_install_leaves_the_workspace_as_it_was` (rows: an unknown name; a package whose `postinst` exits 1; the
    archive answering 403): `AptFailed`, the tag unchanged, no new packages image, no helper left. Control: the tag moves.
  - **(S)** `no_helper_is_left_behind` (rows: success; `AptFailed`; `TimedOut` at 2 s; the request cancelled mid-install).
  - **(S)** `apt_failure_text_reaching_the_core_is_bounded_and_stripped` (a `postinst` printing 10,000 lines, ANSI escapes,
    a bidi override and a NUL): at most 20 lines and 4 KiB, none of those characters.
  - **(S)** `the_build_holds_its_workspace_against_the_idle_reap` (idle period 1 s, the build held 3 s at a test hook between
    update and install): the egress socket is still there and the install completes; after it, the reap runs. Control: with
    the hold removed, the socket is gone and apt fails.
  - `two_installs_in_one_workspace_run_one_after_the_other`.
  - `a_virtual_name_installs_its_provider_and_says_so` (the test archive's package `Provides: meshstead-virtual`).
  - `an_install_of_a_set_already_built_from_this_base_starts_no_helper` (`AlreadyThere`).
  - **(S)** `below_the_floor_no_helper_starts` (stub reader at 5 %: 507, no helper). **(S)**
    `a_build_that_leaves_the_disk_below_the_floor_is_discarded` (the stub reads 5 % only after the commit): `DiskNearlyFull`,
    the new image gone, the tag back where it was.
  - `images_no_workspace_refers_to_are_collected_after_the_grace` (grace 0 in the test). Rows: an untagged image goes; a
    tagged one stays; an untagged one younger than the grace stays.
  - `deleting_a_workspace_removes_its_tag_and_its_unshared_image`. Control: an image a second workspace's tag shares stays.
  - `the_status_warns_when_the_image_cannot_install_packages`.
  - `SandboxApiTests`: the route is in `AllRoutes` (token required); `bad_bodies_are_400_before_the_runner` (rows: unsorted,
    repeated, empty, 201 names, a scratch key).
  - `SealLayoutTests`: the scan's count is the base's plus one.
- [ ] **Step 2: Run** `*PackageBuild*`, `*SandboxApi*`, `*SealLayout*` → FAIL. **Step 3: Implement.**
- [ ] **Step 4: Run** the same and the full Sandbox suite → PASS.
  **Mutation proofs:**
  - give the helper the workspace volume → `…helper_with_no_workspace` red;
  - leave `User` off one exec (the engine's default for a `0:0` container) → green, which is why the exec helper's user is a
    required parameter: the review checks that no exec call omits it (a compile-time property, stated in the PR);
  - pass the container's environment to an exec, or give the helper a non-empty `Env` → `…fixed_environment…` and
    `…base_images_environment…` red;
  - drop `--` before the names → no row goes red, because T1 refuses every leading `-` (stated in the PR: belt and braces);
  - ignore apt's exit code → the unknown-name and `postinst exits 1` rows of `…as_it_was` red;
  - tag before the commit succeeds → `…left_the_workspace_as_it_was` red;
  - remove the helper only on success → `no_helper_is_left_behind` red;
  - drop the hold → `…against_the_idle_reap` red;
  - skip the second floor reading → `…discarded` red;
  - drop the grace → a test racing a commit against collection (in `…collected_after_the_grace`, the young row) red;
  - send `Detail` unstripped → `…bounded_and_stripped` red.
- [ ] **Step 5: Commit** `feat(sandbox): Debian packages built by name in a helper that never sees the workspace, committed as the workspace's image`.

**Shapes:** none (no Wolverine). **Delete:** nothing.

---

### T3b [Opus]: The seal compares image ids; runs carry the set

Needs T3a.

**Files:**
- Modify: `src/Meshstead.Sandbox/SealFlags.cs` (`For` takes the expected image; `Difference` compares ids);
  `WorkspaceContainers.cs` (`ExpectedImageAsync(key)`, cached per key and refreshed on every tag change; used by
  `EnsureLockedAsync`); `PodmanSandboxRunner.cs` (the run path: reconcile the tag with `RunRequest.Packages` before the
  container is ensured); `src/Meshstead.SandboxProtocol/SandboxContracts.cs` (`RunRequest.Packages` (null = leave the tag as it
  is), `RunResult.MissingPackages`).
- Test: Sandbox `Seal/PackageSealTests.cs` (new), `Seal/SealTests.cs` (rows), `Api/SandboxApiTests.cs` (rows).

**Interfaces:**
- **`ExpectedImageAsync(key)`**: the id of `<prefix>-workspace:<key>`'s image when it exists and its base label equals the
  configured base's current id; otherwise the base's id.
- **`Difference`**: `container.Image` (an id) differs from `ExpectedImageAsync(key)` → `"image"`. The name comparison at
  `SealFlags.cs:96` goes.
- **A run** with `Packages` set: when the set is empty, remove the tag. Otherwise, when `<prefix>-packages:<hash>` exists for the
  current base, move the tag to it (a no-op when it is already there). When it does not exist, remove the tag (so every call
  uses the base, consistently), and answer the run with `MissingPackages` = the set. The command still runs.
- **Concurrency:** the tag moves under the key's `Container` semaphore, so a create never reads a tag halfway through a move.
  A container whose image differs while commands are in flight is left to today's rule (nothing new starts in it; it is
  replaced when they end).

- [ ] **Step 1: Failing tests** (`PackageSealTests`, real Podman):
  - **(S)** `a_container_made_from_another_image_is_replaced`. Rows: the base, when the tag points at a layer; another
    workspace's layer; a layer whose base label is an older base; an image rebuilt under the configured name. Each: the next
    command runs in a new container from the expected image. Control: the right image is kept across two commands.
  - **(S)** `a_layer_built_from_an_older_base_is_never_used` (rebuild the test base under the same name with one more file):
    the next run's container is the new base, and the result names the missing packages.
  - `a_run_whose_set_has_an_image_moves_the_tag_to_it` (the undo case: two images, the tag on the second, a run with the
    first set).
  - **(S)** `a_run_whose_set_has_no_image_runs_on_the_base_and_names_the_packages`. Control: with the image there,
    `MissingPackages` is null.
  - `a_run_with_no_packages_field_leaves_the_tag_alone`.
  - `a_run_with_an_empty_set_removes_the_tag`.
  - `file_tools_use_the_workspaces_image` (`GET files` after an install makes the container from the layer).
  - `SealTests`: the existing rows in both profiles, with a layer as the expected image.
- [ ] **Step 2-4:** FAIL → implement → PASS, with the full Sandbox suite.
  **Mutation proofs:** compare names, not ids → the "rebuilt under the configured name" row and
  `…moves_the_tag…` red; ignore the base label → `…older_base_is_never_used` red; keep a stale tag when the image is
  missing → `…runs_on_the_base…` red (the container is the stale layer); move the tag outside the semaphore → no row (a
  race); the review reads it, and the PR says so.
- [ ] **Step 5: Commit** `feat(sandbox): the seal compares image ids, and every run brings the workspace's packages`.

**Delete:** the name comparison at `SealFlags.cs:96`.

---

### T4 [Opus]: The `install_packages` tool, the set the core keeps, and the run's packages line

Needs T3a (the contract), E1 Task 7 (the window, the Network line, `FromOutside`), undo M1 Tasks 1 and 4 (`CommandRun.cs` and the
507). T3b may land before or after; until it does, the sandbox ignores `RunRequest.Packages`.

**Files:**
- Create: `src/Meshstead.Tools/Sandbox/InstallPackagesTool.cs`; `src/Meshstead.Tools/Sandbox/WorkspacePackages.cs` (the
  document); `src/Meshstead.Tools/Sandbox/PackageSets.cs` (the store, the only reader and writer of `WorkspacePackages`).
- Modify:
  - `src/Meshstead.Tools/Sandbox/CommandRun.cs`: E1 Task 7's window open/close and line become one method that both
    `RunAsync` and the tool call (no copy); `RunAsync` sends `Packages` from `PackageSets.ReadAsync`; `Describe` adds the
    packages line (Copy) before the undo note when `MissingPackages` is set;
  - `src/Meshstead.Tools/Sandbox/ISandboxClient.cs`, `SandboxClient.cs` (`InstallAsync`; 507 → the disk-full exception);
  - `src/Meshstead.Tools/ToolsServices.cs` (the tool in the sandbox block; the store scoped);
  - `src/Meshstead.Web/Program.cs` (`opts.Schema.For<WorkspacePackages>().UseOptimisticConcurrency(true)`);
  - `src/Meshstead.Web/Lifecycle/DeleteRoomHandler.cs` (`:76`), `DeleteThreadHandler.cs` (`:90`):
    `session.Delete<WorkspacePackages>(workspace)` beside the taint's;
  - `tests/Meshstead.Web.Tests/FakeSandbox.cs` (installs and their outcomes; records each `RunRequest.Packages`).
- Test: Web `Api/InstallPackagesToolTests.cs` (new), `Api/WorkspaceToolTests.cs` (rows), `Api/JobToolTests.cs` (row),
  `Api/RoomDeleteTests.cs` and `Api/ChatDeleteTests.cs` (rows); Core `CommandRunTests` (the line), `ToolContractTests` (the
  definition).

**Interfaces:**
- **`sealed class WorkspacePackages { string Id; List<string> Names; DateTimeOffset ChangedAt; }`**, id = the workspace key.
  Missing = no packages.
- **`PackageSets`** (`IDocumentStore`, `CheckpointStore`'s pattern, `// Idiom deviation:` naming it): `ReadAsync(key)`;
  `SaveAsync(key, expectedVersion, names)` → saved, or `Raced` on `ConcurrencyException`.
- **`install_packages`**, `ToolEffect.Write`, a long tool (`CommandRun.Timeout`), schema
  `{"packages": string[1..20]}` (anything else in the arguments is ignored; nothing names a workspace).
  - `ApprovalNeededAsync`: `Workspaces.GuardAsync` (guests), then argument errors fail; **no danger check and no card**.
  - `InvokeAsync`, in order: parse; `PackageNames.TryMerge(current, asked)` (errors fail before any sandbox call); when every
    name is already in the set the call still goes (the sandbox answers `AlreadyThere`, or rebuilds a missing image); then
    `CommandRun`'s fixed steps (guest check, taint, note change, the sandbox call inside the window, note call ended,
    visibility), with `InstallAsync(key, new PackagesRequest(merged, seconds, CheckpointId.ForTurn(turn)))`.
  - On `Installed` or `AlreadyThere`: `SaveAsync` with the version read at the start. `Raced` → the race sentence; nothing
    recorded (the next run reconciles the tag to the document).
  - **The result** (Copy): one sentence per outcome; for `Installed`, the asked names with their versions, the count of other
    packages added, the image's size, and (until T6 ships) the undo sentence; then E1's Network line, last.
  - **`FromOutside`** is **true only for `AptFailed`** (its `Detail` is apt's own text, which can quote the archive). A success
    shows only fixed sentences, names from T1's grammar and versions from T1's version grammar, so it is not outside content.
    This departs from E1's rule for commands ("at least one allowed connection"); see Decided 7.
- **`RunAsync`** loads the set once per command (one document by id) and sends it.

- [ ] **Step 1: Failing tests.**
  - `InstallPackagesToolTests` (FakeSandbox, the real `EgressWindows` with a fake policy source):
    - **(S)** `hostile_names_are_refused_before_the_sandbox` (T1's rows): no sandbox call, no window opened, the set unchanged.
    - **(S)** `the_install_opens_a_window_for_its_workspace_and_room_and_closes_it_however_it_ends` (rows: installed; apt
      failed; the sandbox unreachable; 507; the budget given up on).
    - **(S)** `the_set_is_saved_only_when_the_sandbox_answers_installed_or_already_there` (rows: each other outcome, and
      unreachable: the document unchanged).
    - **(S)** `two_installs_racing_record_one_and_tell_the_other` (two sessions read version 1; the second save gets the race
      sentence and the document holds the first set). Control: one install alone saves.
    - **(S)** `a_guest_listening_blocks_an_install`, as `terminal` is blocked. Control: no guest, it runs.
    - **(S)** `a_success_is_not_outside_and_an_apt_failure_is`, through `ExecuteTool` → `ToolExecuted` → `ToolCallCompleted` →
      `StepCall.Outside` (the real handlers). Control rows: both outcomes with an allowed connection in the window.
    - `the_result_names_versions_only_when_they_pass_the_grammar` (a version with a newline shows "version not shown").
    - `the_result_says_why_when_the_archive_could_not_be_reached` (FakeSandbox: `AptFailed` with no allowed connection in the
      window → the unreachable sentence, the Network line last).
    - `the_network_line_is_last_and_the_undo_sentence_is_there_until_undo_removes_packages`.
  - `JobToolTests`: **(S)** `a_jobs_turn_installs_without_a_card` (no `ApprovalRequested`; the call runs).
  - `WorkspaceToolTests`: **(S)** `every_command_carries_the_workspaces_set` (`terminal` and `execute_code`; FakeSandbox records
    it). `a_missing_packages_answer_is_one_line_before_the_undo_note`.
  - `RoomDeleteTests`, `ChatDeleteTests`: **(P)** `deleting_a_room_deletes_its_workspaces_set`,
    `deleting_the_last_chat_of_a_private_workspace_deletes_its_set`.
  - `ToolContractTests`: the definition's name, effect, schema and that it is a long tool.
- [ ] **Step 2: Run** `*InstallPackages*`, `*WorkspaceTool*`, `*JobTool*`, `*RoomDelete*`, `*ChatDelete*` (Web) and `*CommandRun*`,
  `*ToolContract*` (Core) → FAIL. **Step 3: Implement.**
- [ ] **Step 4: Run** the same and the full Core and Web suites → PASS. Codegen → both exit 0.
  **Mutation proofs:**
  - skip `TryMerge` in the core → `…refused_before_the_sandbox` red (the FakeSandbox records a call);
  - open the window after the sandbox call, or close it before the answer → `…however_it_ends` red;
  - save before the sandbox answers → the `AptFailed` row red;
  - drop `UseOptimisticConcurrency` on `WorkspacePackages` → `…racing…` red;
  - `FromOutside = window.Record.Allowed > 0` → the success row red; `false` always → the failure row red;
  - skip the version grammar → its row red;
  - omit `Packages` from `RunRequest` → `every_command_carries…` red;
  - drop the delete line in either handler → its row red;
  - add a danger check → `…without_a_card` red.
- [ ] **Step 5: Commit** `feat(tools): install_packages: Debian packages by name, kept per workspace and sent with every command`.

**Shapes:** wolverine-handlers-fundamentals (the tool's result rides the existing cascaded `ToolExecuted`); the store is
`CheckpointStore`'s explained deviation (its own session per write); the delete handlers keep their existing explicit session
(wolverine-handlers-declarative-persistence, "Choosing how to write": "Need explicit session control").

**Delete:** the duplicate window code, if E1 Task 7 left it inline.

---

### T5 [Pi candidate; Opus review]: The prompt and the README

Needs E1 Task 10 (the workspace block). Deployed with T4.

**Files:** `src/Meshstead.Agent/Turns/PlatformPrompt.cs` (a second text of the workspace block, chosen when the agent's tools
include `install_packages`; `install_packages` joins `WorkspaceTools`); `tests/Meshstead.Core.Tests/PlatformPromptTests.cs`;
`README.md` ("Packages": what an install does, where the image lives, that a runtime-image rebuild means installing again, the
disk it takes, that only Debian's archive in the image is used).

**Tests:** `an_agent_with_install_packages_is_told_how_to_install`; control `an_agent_without_it_is_told_it_cannot`; both
texts pinned to the Copy table. Mutation: choose by `terminal` instead of `install_packages` → the control red.

Commit `feat(prompt): an agent that can install packages is told how`. Deploy note: one cache miss per agent that has the tool.

---

### T7 [Opus]: The milestone test: a package by name, through the guard, kept across containers

Needs T3b, T4 and E1 Task 11a's fixture. Changes no production code.

**Files:** Create `tests/Meshstead.Web.Tests/Seal/PackageInstallEndToEndTests.cs`.

**Setup:** `RealSandbox` with the egress settings and the derived test image; the core's real `EgressListener` on loopback;
a fake `IEgressPolicySource` (the test's switch and room kind); the strict resolver (`deb.test` → `93.184.216.35`); a `dial`
mapping `93.184.216.35:443` to the loopback archive.

**Rows:**
- **(S)** `an_agent_installs_a_package_by_name_through_the_guard`. Private room, policy on: `install_packages(["meshstead-probe"])`
  succeeds; the result's last line names `deb.test:443 ↓`; a following `terminal` command finds `/usr/share/meshstead-probe/ok`.
  Control: policy off → the unreachable sentence, the Network line says the network is off, the file is absent, the set
  unchanged.
- **(S)** `the_same_install_in_a_shared_room_is_refused` (a `p-` key, a shared room). Control: the private room.
- **(S)** `the_package_survives_the_container_and_needs_no_network` (remove the container; policy off; the next command still
  has the file; no connection in its window).
- **(S)** `a_rebuilt_base_image_makes_the_next_command_name_the_missing_package`, then `install_packages` with the same name
  puts it back.
- **(S)** `nothing_installs_with_a_hostile_name` (rows from T1): no sandbox call, no helper ever labelled.
- **(S)** `the_workspace_and_the_helper_never_see_the_egress_token` (the probe package's `ran` file and the workspace's
  environment hold no form of it).
- `apt_get_in_a_command_still_fails_as_10001` (the read-only root; a reminder that nothing changed for the agent's own user).

- [ ] **Steps:** FAIL (it cannot pass before T3b and T4 are merged; write it on the merged tree) → PASS, with the full Core,
  Sandbox and Web suites. **Mutation proofs:** give the helper the default allow-all policy → the shared-room row red; skip the
  tag (create workspace containers from the base) → the survives row red; skip the run's reconcile → the rebuilt-base row red.
- [ ] **Commit** `test(d1): an agent installs a Debian package by name through the guard, and it stays`.

**Optional, owner go, live:** add two rows to E1 Task 16's throwaway-stack run: `install_packages(["ffmpeg"])` from the real
archive, timed, then `ffmpeg -version` in the next command. Never the running install.

---

## D1-M2: undo takes packages away

### T6 [Opus]: Undo and redo restore the set

Needs T4 and undo M1 Task 7 (the last of undo M1's strict order on `CheckpointStore.cs`).

**Files:** Modify `src/Meshstead.Tools/Sandbox/WorkspaceCheckpoint.cs` (`List<string>? Packages`, the set before the turn's
first change; `List<string>? PackagesBeforeUndo`, the set when its undo began); `CheckpointStore.cs` (the note-change path
captures `Packages`; `UndoAsync` sets the document to `Packages` and keeps the present in `PackagesBeforeUndo`; `RedoAsync` puts
`PackagesBeforeUndo` back; settle counts a set that changed as a change); `PackageSets.cs` (a method that stages its write
into a session the caller owns, so the record and the set commit together); `InstallPackagesTool.cs` (drop the undo sentence).
Test: Web `Api/UndoTests.cs` (rows), Sandbox-backed `Seal/PackageInstallEndToEndTests.cs` (one row).

**Rules:**
- A turn that changed only its packages is changed (its card offers Undo). Settle compares the set at the end with
  `Packages` as well as the fingerprint.
- Undo of an earlier turn that also undoes later ones (`AlsoUndoes`) restores the set from before the earliest.
- The record's stamp and the set are written in one commit; a version conflict on either retries the whole step, as
  `CheckpointStore` does today.
- After an undo the restore has already removed the container; the next run carries the restored set and T3b moves the tag
  (instant when that image is still there, a missing-packages line when collection took it).

- [ ] **Step 1: Failing tests** (`UndoTests`):
  - **(D)** `undoing_a_turn_that_installed_a_package_takes_it_out_of_the_set` (the next `RunRequest.Packages` lacks it).
  - **(D)** `redo_puts_the_package_back`.
  - **(D)** `a_turn_that_only_installed_counts_as_changed`. Control: a turn that only read files is not listed.
  - `undoing_an_earlier_turn_restores_the_set_from_before_it`.
  - **(D)** `the_record_and_the_set_commit_together` (a conflicting write to the set between load and save: neither is
    written, the step retries, both end consistent).
  - Seal row: `after_undo_the_next_command_has_no_package`.
- [ ] **Step 2-4:** FAIL → implement → PASS, with the full Web suite and codegen.
  **Mutation proofs:** settle by fingerprint only → `…only_installed_counts_as_changed` red; undo files without the set →
  the first row red; save the set in its own session → `…commit_together` red; redo without `PackagesBeforeUndo` → the redo
  row red.
- [ ] **Step 5: Commit** `feat(undo): undoing a turn takes away the packages it installed`.

**Shapes:** as T4; the multi-document commit follows `CheckpointStore`'s existing one-session writes.

---

## The install, end to end

1. **The agent asks.** It calls `install_packages({"packages": ["ffmpeg"]})`. Only an agent whose list has the tool is offered
   it; an admin adds it, as with every tool. `apt-get install` typed into `terminal` still fails as it does today (the agent is
   10001 on a read-only root), and the prompt says to use the tool.
2. **The core checks the name.** `PackageNames.IsValid` on each, the merge with the workspace's set, the 20 and 200 bounds.
   A refused name never leaves the core. Guests are refused. No card, for a person or a job.
3. **The core opens the window.** For the turn's workspace (`Workspaces.For`: the person's when the turn speaks to one person,
   the room's otherwise) and the turn's room, as for a command. E1 decides there: the org switch, the room's kind (and from E1
   Task 13 the room's switch), port 443, the floor of special and local addresses, known secrets in the name, the attempt and
   connection caps.
4. **The sandbox checks again and builds.** Same grammar; the floor; a helper from the runtime image with only the workspace's
   socket folder; `apt-get update` and `install` as root in the helper; apt resolves the name **locally**, against Debian's
   signed indexes it just fetched. A name that is not in the archive never leaves the helper: apt fetches only the indexes and
   the `.deb` files of packages that exist.
5. **Which hosts.** Only what the image's sources name: `https://deb.debian.org` (the archive and the security archive),
   verified by apt against the Debian archive keyring in the image. The guard has no list (E1 Decided 3): it is the sources
   file, root-owned in the image, that fixes the archive, and apt's signature check that fixes the content.
6. **Where it lands.** In a new image layer in the sandbox user's Podman storage, keyed by the base image and the set. Not in
   `/workspace`. The workspace's container is made from it at its next use: same flags as before, 10001, read-only root.
7. **What persists.** The set, in the core (`WorkspacePackages`); the image, in the engine, tagged for the workspace. A new
   container, an idle reap, a sandbox restart: the next command has the packages, with no network. A runtime image rebuild or
   collection: the next command says which packages are missing, and one `install_packages` call puts them back.
8. **Undo** (D1-M2): undoing the turn takes the package out of the set with the files.
9. **Disk.** The floor before and after the build (undo M1's `f_bavail` reading); E1's 2 GiB download ceiling per window bounds
   one install's download. No per-workspace cap (recon C4.6; the soft cap is D6). The result states the image's size.

## Host steps

| Step | Needed for | Who |
|---|---|---|
| E1 Task 4's folder and three `.env` keys | E1 M1, so D1 | **Owner go** |
| Runtime image rebuilt as the sandbox user (E1 Task 6, then T2) | T3a's deploy | The deploy routine (pre-authorised deploys of reviewed work); not a host change |
| Turning workspace network on for the org (E1 Task 8) | Any install reaching the archive | **The owner's act**, with a passkey; recommended only after undo M1's floor or H6 |
| Adding `install_packages` to an agent | Any agent installing | An admin's act |
| **H6** (dedicated XFS sandbox filesystem) | Nothing blocks on it | **Owner only.** Recommended before many installs: each package set is an image layer on the root filesystem Postgres shares (76 % used when recon read it) |
| H1 | Done (2026-11-18) | |
| H2, H3, H5's load test | Not used by D1 | |
| T0's probe | T3a | Container-only, the login user's Podman, reaches `deb.debian.org`; no host change |

## Security review points

1. **The name in front of a root exec.** One grammar, two call sites, `--` before the names, apt's exit code as the gate. The
   narrowings (no trailing `-`) close apt's removal suffix; T0 item 4 settles whether apt 3.x reads any name inside the grammar
   as a pattern, and T3a switches to `?exact-name()` if so. Reviewers: try to get anything but a package name into the argv.
2. **Root code is Debian's, and runs where no agent is.** The helper never mounts the workspace or a checkpoint volume, its
   environment and argv are fixed, `policy-rc.d` stops services, the root filesystem is committed only from it. The residual is
   Debian's own supply chain: a hostile or compromised signed package runs its maintainer scripts as the sandbox account's
   user-namespace root with six capabilities, under D0's seccomp, with no-new-privileges and the network only through the
   guard. An escape from there needs a kernel bug and lands as the sandbox account (which owns the Podman socket and every
   workspace), the same blast radius as today's checkpoint helpers. Stated in the README.
3. **No registry allowlist, on purpose.** apt's integrity comes from the archive's signatures and https, not from the path.
   The helper's connections share the workspace's window and are attributed to it (the Network line shows them). An allowlist
   would be a second policy concept for no integrity gain (egress §7, E1 Decided 3). Reviewers: confirm nothing writable by
   10001 is read by apt (`/etc/apt`, keyrings: T2's rows).
4. **Typosquatting.** Debian main is curated: no one publishes into it by choosing a name. A wrong guess fails, or installs a
   different curated package; the result names exactly what was installed and how many more. The real typosquat risk is in
   pip and npm, which E1 already opened as 10001, and which D1 does not change.
5. **Injection from package metadata.** A model sees only fixed sentences, names that passed T1, versions that passed T1's
   version grammar, sizes and counts. apt's own text reaches it only on failure, cut to 20 lines and 4 KiB, stripped of
   control and format characters, and marked outside (Decided 7). Maintainer-script output and debconf notes are never shown.
6. **Exfiltration by name.** A name that is not in the archive goes nowhere (resolved locally). Which real packages are
   fetched is a few bits through Debian's mirror logs, the residual dev already documents (`:292-293`).
7. **The seal's image check.** Ids, not names; the base label; a stale layer is never used. A container made from anything
   else is replaced. Reviewers: try a container whose image is another workspace's layer.
8. **Secrets.** No token in the helper or in the committed image; the image's environment equals the base's (T3a's row).

## Copy (every new sentence a person or a model reads)

| Where | Text |
|---|---|
| Tool description (`install_packages`) | Installs Debian packages by name into this conversation's workspace, from Debian's package archive (for example ffmpeg, imagemagick, sqlite3). They stay installed: every later command has them. Give names only, without versions, options or file paths. It can take a minute or more, needs the workspace's network, and restarts the workspace's container at the next command, which stops anything left running in the background. Python and Node packages need no install: use pip or npm with terminal. |
| Argument, `packages` | The Debian package names, 1 to 20. |
| Result, installed | Installed: {name} {version}, … {With {n} more packages they need.} From the next command on, the workspace has them; its container restarts then, which stops anything left running in the background. They take {size} on disk. |
| Result, until T6 ships (appended) | Undoing this reply won't remove these packages yet. |
| Result, already there | Already installed: {names}. |
| Result, put back | Put back: {names}. They were missing from this workspace's container. |
| Result, apt failed | Nothing was installed. apt said: {detail} |
| Result, archive unreachable | Nothing was installed: Debian's package archive couldn't be reached. The Network line below says why. |
| Result, timed out | Nothing was installed: the install took longer than {s} seconds and was stopped. |
| Result, disk | The sandbox's disk is nearly full. Nothing was installed. |
| Result, image can't install | Nothing was installed: this server's workspace image can't install packages yet. An admin can rebuild it (see the README). |
| Result, race | Nothing was recorded: another change to this workspace's packages landed at the same time. Try again. |
| Argument errors | Give from 1 to 20 package names in "packages". · "{name}" isn't a Debian package name: use lowercase letters, digits and + - . only, starting with a letter or digit, with no version or option. · This workspace already has {n} packages, the most it can keep. |
| Version not shown | (version not shown) |
| A virtual name | {name} (provided by another package) |
| Command result, packages line | Packages: {names} aren't installed in this workspace right now. Call install_packages with them to put them back. |
| Prompt, workspace block, last sentence for an agent with the tool (replaces E1's "You can't install system packages…") | To add a system package (ffmpeg, say), call install_packages with its Debian name: it stays installed in this workspace. apt-get and sudo don't work here. |
| Sandbox status warning | The runtime image {image} can't install packages: it predates them. Rebuild it as the sandbox user (see the README). |
| E1's "Off, what turning it on means" (edited) | …package installs (Debian packages for agents given install_packages, pip, npm, NuGet), git over https… |

## Order and dependencies

| Lane | Task | Model | Needs | Start |
|---|---|---|---|---|
| M1 | T1 Name grammar | Opus | none | **now** |
| M1 | T2 Image: https, policy-rc.d, label | Sonnet | E1 Task 5 | after E1 5 |
| M1 | T0 Probe (DP8 through the socket, apt facts) | Opus | E1 4, 5, 6; T2 | after E1 6 |
| M1 | T3a Package builder and route | Opus (+T3) | T0, T1, T2, E1 4, 6, undo M1 4 | after T0 |
| M1 | T3b Seal by image id; runs carry the set | Opus (+T3) | T3a | after T3a |
| M1 | T4 Tool, document, packages line | Opus (+T3) | T3a, E1 7, undo M1 1, 4 | after T3a and E1 7 |
| M1 | T5 Prompt and README | Pi (Opus review) | E1 10 | any time; deploys with T4 |
| M1 | T7 Milestone test | Opus | T3b, T4 | last |
| M2 | T6 Undo restores the set | Opus (+T3) | T4, undo M1 7 | after undo M1 7 |

**Critical path:** E1 Task 6 → T0 → T3a → T3b → T7, with E1 Task 7 → T4 beside T3b. E1 Task 6 itself sits behind E1 1 → 3 → 4.
Usable also needs E1's dial lane (2, 8, 9, 10) deployed, undo M1 Task 4 deployed, and the owner turning the switch on.

**Date.** Today (2026-11-17) E1 Task 1 is in review, Task 5 in implementation, Tasks 3, 4, 6 and 7 not started; undo M1 Task 1
is in review. With one Opus task and its deep review taking about a day each and running in parallel where the table allows:
E1 Task 6 merges around 11-20 to 11-21; T0 the same day; T3a around 11-22; T3b and T4 around 11-23; T7 around 11-24.
**The 11-24 target holds only if E1 Tasks 3, 4 and 6 and T3a each pass review in one round.** Realistic: D1-M1 deployed and
usable **2026-11-25 to 11-26**; D1-M2 (undo) around **11-27 to 11-28**, after undo M1 Task 7.

## What needs the owner's go or judgment

- Q1 and Q2 below (they change owner-marked points of the dev design).
- The host steps marked owner in the table: E1 Task 4's folder and keys; turning the org switch on; H6, if wanted.
- Optional live rows on E1 Task 16's throwaway stack.

## Open questions for the owner

- **Q1. The install is a tool, not the habitual `apt-get install` inside a command.** Dev component 2 (owner-marked) has both:
  a Meshstead tool and shims for `apt-get`, `apt` and `sudo` that forward to the service, "so the habitual command works".
  Forwarding needs `control.sock` and, to put a package in the command that asked, a live install as root in the container the
  agent runs in (recon C6.1's two exec shapes, the self-check, a writable root). **Default:** D1 ships the tool only; a script
  that runs `apt-get install` fails as it does today, and the agent installs with the tool and runs the script again.
  `control.sock` and forwarding shims are reconsidered with D3, which needs `control.sock` for servers anyway.
- **Q2. No "Turn on dev" switch in D1.** Dev settled point 3 ("Dev rooms. Admins only… reversible") and recon's D1 row have an
  admin turn a room to dev, with an audit event and a notice. With installs in a helper, a workspace that has packages differs
  from one that has none only in its image: the agent's container, its user, its capabilities and its root filesystem are
  unchanged. **Default:** the dials are the ones that already exist: an admin adds `install_packages` to an agent, and the
  org's workspace network (passkey, acknowledgement, audit, off at once) lets it reach the archive. A dev-room setting returns
  in D3 or D4 if servers or previews need one.
- **Q3. A successful install is not outside content.** E1 marks a command's result as outside when it made any allowed
  connection (E1 Task 7's binding point), which would also block saving a skill or a job in the same reply as an install.
  **Default:** an install's success shows only fixed sentences and grammar-checked names and versions, so it is not marked; an
  apt failure is. Say no and every install marks its chat, as a `curl` does.

## Decided in this plan (default; the owner can override)

1. **One primitive: build the image for a set.** No live install, no replay at container start. A failed build changes
   nothing.
2. **Root only in the package helper**, which never mounts a workspace. The agent's container keeps E1's workspace profile.
3. **The core owns the set** (one document per workspace, recon C3.1). The engine keeps one tag per workspace as a cache;
   the service keeps no state of its own.
4. **The seal compares image ids**, so a rebuilt runtime image is noticed (and replaces containers once).
5. **Debian over https, only the image's sources.** No other archive, PPA, version pin or local file. No allowlist in the guard.
6. **`--no-install-recommends`.** Smaller sets; an agent names a recommended package when it wants one.
7. **Outside content:** an apt failure is; a success is not (Q3).
8. **Packages are the workspace's,** wherever its turns come from. A person's packages in their private chat with an agent are
   also there when a shared-room turn speaks only to that person (it runs in the same `p-` workspace).
9. **Collection is engine-derived:** an image no workspace tag refers to goes after ten minutes. Undo to a set whose image was
   collected is a missing-packages line and one install call (D5 adds a grace that keeps previous sets).
10. **Names are never logged;** counts and sizes are.
11. **Until T6, the result says undo won't remove packages,** rather than letting an undo be silently partial.
12. **Bounds, not quotas:** 20 names per call, 200 per set (request and label size). The floor and E1's per-window download
    ceiling bound the disk; the soft cap is D6.

## Deliberately not built

- `control.sock`, the forwarding shims, a live install, the dev profile (user `0:0` agent containers, the self-check, writable
  root, noexec `/tmp`), a dev image with pinned toolchains, a dev-room switch, limit tunables (all recon's D1 row; Q1, Q2).
- Removal by tool, versions, other archives, `apt-get update` as its own operation, a package search tool.
- Shared-layer grace, the drift report, an admin list of packages, the footprint line (D5, W5, D6).
- A replay of the set at container start.

## What can be deleted

From recon's D1 row, before any of it is built:
- The dev profile and its seal delta (user `0:0`, six capabilities in the agent's container, writable root, noexec tmpfs):
  the agent's container never changes.
- The two exec shapes in an agent container, the required-user rule there and the runtime self-check (C6.1): no root exec ever
  runs in an agent's container. The required user argument stays, for the helper's exec.
- `control.sock` in D1, and the `apt`/`apt-get`/`sudo` shims (Q1).
- The "Turn on dev" switch, its acknowledgement checkbox, its audit kind and its notice (Q2).
- A separate dev image and pinned toolchains: the runtime image gains three small changes.
- The 10001-writable-directories image fix (`/var/tmp`, `/run/lock`, DP0): the root stays read-only for the agent.
- Limit tunables in D1 (C6.3): a helper keeps the workspace's limits, and an install fits in them; tunables return with D3 if
  servers need more.
- Recon's D5 shrinks: content-addressed images already share a layer between workspaces with the same set and base. D5 keeps
  only a grace for previous sets.
- D1's replay (recon `:368`): never built.

From this plan, candidates the review should weigh:
- **The workspace tag.** If every container-creating call carried the set, the tag could go; it stays because five GET routes
  would otherwise grow a set parameter.
- **The second floor reading** after the build: it could go if E1's download ceiling is judged enough; it stays because an
  unpacked layer can be several times its download, on the filesystem Postgres uses.
- **`Added` and the size in the result:** nice to have; one line each.

## Risks

1. **Disk.** Each set is an image layer on the sandbox's storage, which on APPSVR2 is the root filesystem Postgres shares.
   Mitigations: the floor before and after, E1's download ceiling, collection, the size in every result, H6 recommended.
   Still open: many workspaces with large distinct sets; nothing caps one workspace (D6).
2. **The seal change replaces containers once** at deploy, and the id comparison costs one image lookup per container check
   (cached per key). A mistake in the expected-image rule could replace a container on every command (the spike's bug, in
   image form); T3a's two-consecutive-commands row and T3b's control rows are there for it.
3. **apt's behaviour is assumed until T0 runs:** that it honours the proxy for https, that names inside the grammar are not
   patterns, that its download sandbox works with six capabilities and no-new-privileges, and that the compat commit leaves the
   base's environment. If T0 items 1-3 fail, D1 is re-planned on recon's live-install design.
4. **Install time against the tool's budget.** A large set may not fit a tool budget (180 s for an agent that sets none); the
   result says so and nothing is kept. Rebuilding after a runtime-image upgrade costs one install per workspace with packages.
5. **The 11-24 date** depends on E1's critical path; see Date.

## Contradictions and stale points in the existing specs (for a ruling)

1. **Recon's closing status says the edits to the dev design and the undo spec are "still to be made, before D1 is planned"**
   (recon `:882`). They are not made on `origin/dev` cf22a3e: dev still has home/workplace tiers, build step 7, the fallback
   network, the 7-day grace, AppArmor and the old P numbering. This plan is written against the reconciliation, not dev's text.
   Ruling needed: make those edits (plus the ones this plan's Q1-Q3 imply) in one docs PR, before or with T3a.
2. **C2.2 vs E1 revision 2.** Recon C2.2 has a one-person room's network on and puts the shared-room acknowledgement in the
   "Turn on dev" dialog; E1 revision 2 makes every shared room off whatever its member count, with the room switch (Task 13,
   passkey) as the acknowledgement. Recon's D1 row ("with C2.2's acknowledgement") predates that. Under this plan the room
   switch is the only shared-room gate.
3. **`control.sock` "from D1".** Egress revision 3 §1 item 1 and recon C1.2 put `control.sock` in D1; E1's "Deliberately not
   built" lists it under D1-D4. This plan moves it to D3 (Q1).
4. **C6.1's dev container (user `0:0`, two exec shapes, self-check) and C6.3's limit tunables "shipped in D1"** are not needed
   under this plan (Q2, What can be deleted). The probe findings behind C6.1 (DP0) still hold and still bind any future design
   that runs root in an agent's container.
5. **Who keeps the package list.** Dev component 2 says "in the service's own state" (dev `:140-141`); recon C3.1 says the core.
   This plan follows C3.1, with an engine tag as a cache; the tag is engine state like a volume, not a store of the service's.
6. **E1's rule for outside content** (any allowed connection) and this plan's Decided 7 differ for installs (Q3).
7. **Recon C9 says a layer helper has "its own socket directory and forwarder"**; this plan's helper uses the workspace's own
   key folder (its connections must count in that workspace's window and obey its room). If C9 meant a separate key, it would
   need a window E1 does not open.
8. **Dev component 3's "live install puts the package in the running container at once"**: here the package is there from the
   next command, after a container restart. Background processes in the workspace stop then (said in the result).
9. **The prompt sentence.** Egress §4's recon C2.4 note has "the dev block" replace the "can't install" sentence "in a dev
   workspace (D1)"; here the choice is by whether the agent has `install_packages`.
10. **Undo M1 Decided 5** (the floor is an operator setting, not an admin-UI tunable) departs from the owner's admin-UI rule;
    D1 relies on that floor as is and adds no tunable.

## What was not verified

- No code was built or run for this plan; T0 has not run.
- apt 3.x's handling of `https_proxy`, of patterns in `apt-get install`, of its `_apt` sandbox under six capabilities and
  no-new-privileges (T0 items 1, 4).
- What Podman 5.7's compat `POST /commit` records in the image's config, and whether Docker.DotNet's commit call sends labels
  as T3a needs (T0 item 2).
- That `stat -f /` in the helper reads the storage filesystem (T0 item 6).
- That an overlay commit's peak disk use is about twice the layer (assumed; T3a's second floor reading covers it either way).
- E1 Tasks 3-7 are not built; their names (`EgressWindows.OpenAsync`, `NetworkLine.Of`, `EgressSockets.HostFolder`) are from
  the E1 plan.
- Hindsight was not searched.
