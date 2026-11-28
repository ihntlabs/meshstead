# Containers in microVMs (T12) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** An agent in a microVM workspace with sudo can run a project's compose stack as written (services by name) and build, run and push images, through the guard, and every text says so truthfully.

**Architecture:** Guest-image-only changes (`deploy/vm/`): an overlay `storage.conf`, a `docker` shim over `podman`, and a compose wrapper that runs Debian's podman-compose 1.3.0 inside its own Python process and patches two of its functions: network creation becomes a no-op, and each container's argument list is rewritten (before the image only) onto the machine's network with every name of the resolved project mapped to `127.0.0.1`. podman-compose keeps all file handling (paths, env files, `extends`, interpolation, profiles). A guest-only image label tells the core the guest has this. The core learns "this sandbox is microVM with containers" from the sandbox status it already serves, cached, and the workspace block and the admin checkbox follow it. The container backend is untouched.

**Tech Stack:** bash and python3 (PyYAML, already a podman-compose dependency) in the guest; .NET 10 (xUnit v3 + Shouldly, KVM rows); Vue 3 + vitest.

**Spec:** `docs/superpowers/specs/2026-11-27-containers-in-microvms-design.md` (approved by the owner 2026-11-27).

## Global Constraints

- No change to the container backend: `deploy/workspace/containers/*`, `deploy/sandbox-runtime.Dockerfile` and the Seal golden files stay byte for byte.
- Nothing weakens the wall: no device, no host access, no network interface in the guest, no path around the guard.
- Guest files the agent must not change live in the root-owned lower (`/usr/bin`, `/etc`), never `/usr/local/bin` (the agent may own it in rooms).
- No pods: podman-compose runs with `--in-pod false`; Podman's catatonit stays out of its view.
- The compose file is never rewritten or copied: podman-compose reads the caller's files where they are.
- Exact copy: the admin note `Always on where commands have sudo: this sandbox runs each machine as a microVM.`
- Exact copy, the workspace block under microVMs (`PlatformPrompt.ContainersMicroVm`):
  `In your workspace you can build and run containers with podman, or with docker, which runs podman. Every container shares your machine's network: reach a service at localhost:<port>, or by its compose service name, which points to localhost; -p publishing does nothing, and two services cannot listen on the same port. docker compose, docker-compose and podman-compose run a compose file as written on that network. Pulls, builds and pushes go through your workspace's network like any command. Images live in the machine: an undo keeps them, and resetting the machine or a new system removes them. This holds wherever your commands have sudo. Stop a stack you no longer need with docker compose down.`
- Tests proportionate (owner): one or two cases per rule; KVM rows run with `remote-test-vm.sh`, network rows behind `MESHSTEAD_TEST_NETWORK=1`.

## Review Focus

1. A real-world compose file: top-level `networks:`, per-service `networks:` and `ports:`, `container_name`, `depends_on` with `condition`, `build:` with a context. The wrapper must strip what host networking forbids and keep the rest (Task 1 compose row uses all of these but `condition`).
2. Compose invocations beyond `up`: several `-f`, `-p name`, `--project-directory`, run from a subfolder, and `ps`, `logs`, `down`, `exec`, `build` passing through with the same rewrite (Task 1 row runs `up -d`, `ps`, `down` with `-f` and `-p`).
3. A build whose `RUN` needs the network gets the proxy (Task 1 build row).
4. Sandbox status unreachable when a turn's prompt is built: the last known answer is kept; never known → today's texts (Task 2 unit rows).
5. `sudo podman` (rootful) in a person machine: its store is on the overlayfs root at `/var/lib/containers`; not tested, the reviewer checks the config leaves it working (overlay or Podman's own fallback).

---

### Task 1: The guest runs containers the normal way

**Files:**
- Create: `deploy/vm/guest-storage.conf`, `deploy/vm/docker`, `deploy/vm/meshstead-compose`
- Modify: `deploy/vm/guest-root.Dockerfile` (after the `FROM ${RUNTIME_IMAGE}` stage's copies, as root; `LABEL meshstead.guest-compose="1"`)
- Modify: the guest build context lists: `KvmFixture.GuestContextFiles()` (tests/Meshstead.Sandbox.MicroVm.Tests/KvmFixture.cs:59), `deploy/build-runtime.sh:65`, and `DeployScriptTests`' fixture (:64)
- Modify: `/home/jeff/source/porchlight/.superpowers/remote-test-vm.sh` (untracked helper): forward `MESHSTEAD_TEST_NETWORK` when set
- Modify: `README.md` ("Containers in an agent's machine": the microVM paragraph; "The workspace": sudo bullet)
- Test: `tests/Meshstead.Sandbox.MicroVm.Tests/VmContainersTests.cs` (new, `[Collection("kvm")]`, `VmRig.KvmAsync` + `StubCore` as `VmEgressTests.apt_pip_and_npm_go_through_the_proxy` does)

**Interfaces:**
- Produces: in the guest, `/etc/containers/storage.conf` = `driver = "overlay"` with the runtime image's `rootless_storage_path` unchanged; `/usr/bin/docker` (`compose` → `/usr/bin/docker-compose`, else `exec podman "$@"`); `/usr/bin/docker-compose` and `/usr/bin/podman-compose` → `/usr/bin/meshstead-compose`; Debian's podman-compose moved aside with `dpkg-divert --rename --divert /usr/bin/podman-compose.real /usr/bin/podman-compose`.
- `meshstead-compose <args>` (python3, root-owned in `/usr/bin`): `import podman_compose`; if `podman_compose.__version__ != "1.3.0"` print `meshstead-compose supports podman-compose 1.3.0 only (found X)` and exit 2. Refuse `--project-directory` with `podman-compose 1.3 has no --project-directory: run the command from that folder.` (exit 2). Patch, then call `podman_compose.main()` with `sys.argv` as given:
  - the network-creation step (`assert_cnt_nets` in 1.3) → does nothing;
  - `container_to_args(compose, cnt, detached, no_deps)` → call the original, then rewrite only the options before the image (the image is at `len(args) - len(command) - 1`, from `cnt`): remove `--network[=]…` (including `name:alias=…` forms), `--network-alias[=]…`, `--hostname …`/`--hostname=…`, `-p …`/`--publish[=]…`, `--no-hosts`; add `--network host`, one `--add-host <n>:127.0.0.1` per name, and `--env no_proxy=<v>` and `--env NO_PROXY=<v>` where `<v>` is the service's own value (else `localhost,127.0.0.1`) followed by the names;
  - after argument parsing (the hook that sets `compose.global_args`, 1.3's `_parse_args`), force `in_pod` to false whatever the caller passed.
  The names are collected once from the resolved model (`compose.services` after `_parse_compose_file`): every service name, `container_name`, `hostname`, every network `aliases` entry, and `links` aliases. The command after the image is never touched.
- `/usr/bin/docker` (bash): `compose …` → `exec /usr/bin/meshstead-compose "${@:2}"`; else `exec /usr/bin/podman "$@"`. `/usr/bin/docker-compose` is a link to `meshstead-compose`; Debian's `/usr/bin/podman-compose` is diverted (`dpkg-divert --rename --divert /usr/bin/podman-compose.real`) and replaced by a link to `meshstead-compose`.
- Image label `meshstead.guest-compose="1"` (guest stage only): read by `RootImage` (src/Meshstead.Sandbox.MicroVm/RootImage.cs:56) as `Compose`, and reported as `MachineInfo.GuestCompose` (Task 2).

- [ ] **Step 1: Failing KVM rows** in `VmContainersTests`, each behind the network switch:
  - `a_person_machine_pulls_builds_and_runs_through_the_guard`: in a Person machine, `podman info --format '{{.Store.GraphDriverName}}'` prints `overlay`, as the agent and under `sudo`; `docker pull docker.io/library/alpine:3.20`; a Containerfile `FROM docker.io/library/alpine:3.20` / `RUN apk add --no-cache jq` / `RUN rm /etc/motd && echo changed > /etc/issue` / `RUN jq --version > /v && test ! -e /etc/motd && grep -q changed /etc/issue` built with `docker build -t localhost/t12 .` and again with `sudo podman build` (both stores: copy-up and a whiteout over a lower layer); `docker run --rm localhost/t12 sh -c 'cat /v; apk add -q --no-cache curl && curl -fsS -o /dev/null https://dl-cdn.alpinelinux.org/alpine/ && echo run-net-ok'` prints `jq-` and `run-net-ok` (a running container's https egress, a fresh CONNECT to 443). Asserts: each step exits 0; the core's hosts include `registry-1.docker.io` and `dl-cdn.alpinelinux.org`; every preamble carries the machine's key. Then `docker push localhost/t12 push.test/t12` exits non-zero and `push.test` is among the core's hosts (a push reaches the guard).
  - `a_room_machine_with_root_runs_containers`: the same pull and `docker run --rm … echo room-ok` in a Room machine (RoomRoot default on): prints `room-ok`.
  - `a_compose_stack_runs_as_written`: in `/workspace/proj/sub`, a compose file with a top-level `networks: {backend: {}}`; `db` (alpine, `container_name: pg`, `hostname: dbhost`, `networks: {backend: {aliases: [database]}}`, `ports: ["5432:5432"]`, an nc loop answering HTTP on 5432 as the spike did, a `healthcheck` that `nc -z 127.0.0.1 5432`); `web` (`depends_on: {db: {condition: service_healthy}}`, `networks: [backend]`, `env_file: ./web.env` with `GREETING=hi`, `wget -Y off -q -O- http://db:5432/` then `pg`, `dbhost`, `database`, and `echo $$GREETING`; and a second file `compose.extra.yaml` with a service `cache` that `extends: {file: base.yaml, service: base}` where `base.yaml`'s `base` has `container_name: cachebox`, and `web` also fetches `http://cachebox:6379/` from it). Run from `/workspace/proj` with `docker compose -f sub/compose.yaml -f sub/compose.extra.yaml -p t12 up --abort-on-container-exit --exit-code-from web` → exit 0, the answer five times and `hi`; and `docker compose -p t12 --in-pod=true -f … up -d db` still makes no pod. Then `docker compose -p t12 -f … up -d db`; `podman ps --filter status=running --format '{{.Names}}'` lists `pg`; `podman pod ps -q` prints nothing; `guest-busy` counts it (non-zero); `docker compose -p t12 -f … down` exits 0, `podman ps -aq` prints nothing, `guest-busy` prints 0. `command -v podman-compose docker-compose` both resolve to `/usr/bin/`. Also `sudo podman run -d --rm docker.io/library/alpine:3.20 sleep 300` → `guest-busy` non-zero (rootful containers count; if not, fix `guest-busy` and rule).
  - `a_refused_registry_is_refused`: with a `StubCore` that refuses `registry-1.docker.io` (extend its refusal to take a host, as `a_refused_host_is_a_403_with_the_sentence` refuses `refused.test`), `docker pull` exits non-zero and no other host was reached. (Ruling, a change to the approved spec's test list, reported to the owner: the spec asks for a pull through the real guard and a refusal with the network switch off. The guard and the switch are the core's, unchanged here and tested there (`EgressGateTests`), and the VM has no network interface, so these rows prove containers' traffic takes the machine's one way out, with its key, through the stand-in.)
- [ ] **Step 2:** `MESHSTEAD_TEST_NETWORK=1 remote-test-vm.sh <wt> tests/Meshstead.Sandbox.MicroVm.Tests --filter-class "*VmContainersTests"` → the rows FAIL (`vfs`; netavark bridge; docker not found), and the summary shows 0 skipped.
- [ ] **Step 3:** Write the three files and the Dockerfile lines (copy `0644`/`0755`, `root:root`; `dpkg-divert` as above). If either build fails on the overlayfs root (containers/storage may refuse native overlay on an overlay backing store), apply the spec's fallback in a guest-only file (the runtime image, which also copies `guest-init`, stays byte for byte; both guest build lists carry the new file): two folders of the layer disk beside `upper/` (`containers-agent/` owned 10001, `containers-root/` owned 0, mode 0700), bound `nosuid,nodev` over `/var/lib/meshstead-containers/storage` and `/var/lib/containers/storage` before the layer is detached, each target path checked component by component for symlinks first; record it as a ruling.
- [ ] **Step 4:** Same command → all four PASS. Then the whole MicroVm project and `tests/Meshstead.Sandbox.Containers.Tests` (golden files unchanged) → PASS.
- [ ] **Step 5:** One KVM row in `VmLifecycleTests` beside `a_room_has_root_unless_it_is_turned_off`: the alpine archive staged in `/workspace` as `BootHarnessTests.AlpineTarAsync` does; with `RoomRoot` on, `podman load` and `podman run --rm … true` succeed (control); with it off, `podman load` fails with the `newuidmap` permission error (the `nosuid` root), confirming the spec's "no containers in rooms without root". Run, PASS.
- [ ] **Step 6:** README: the microVM sentence of "Containers in an agent's machine" says what the spec's Goals 2-5 give and that rooms with room root off have none; the `vfs`, `-p`, `network_mode: host` lines are scoped to the container backend. Commit `feat(sandbox): containers in microVMs run as on a normal machine`.

### Task 2: The agent is told the truth

**Files:**
- Create: `src/Meshstead.Core/Sandbox/ISandboxShape.cs` (the interface; Agent references Core, not Tools), `src/Meshstead.Tools/Sandbox/SandboxShape.cs`
- Modify: `src/Meshstead.SandboxProtocol/SandboxContracts.cs:124` (`MachineInfo` gains `bool GuestCompose = false`, additive), `src/Meshstead.Sandbox.MicroVm/RootImage.cs` and the status path to `MachineInfo` (`SandboxRunner.cs:103` via `BackendStatus`); `ToolsServices.cs:156` registers the shape for a configured and an unconfigured sandbox (unconfigured: always false); the three tests calling `DecideNextHandler.Handle` directly (`StepCancellationTests.cs:39`, `StepTurnTests.cs:585`, and the third found by grep) pass a false shape
- Modify: `src/Meshstead.Agent/Turns/PlatformPrompt.cs`, `src/Meshstead.Agent/Turns/PromptBuilder.cs:131-160`, `src/Meshstead.Agent/Turns/DecideNextHandler.cs` (the `Build` call at :277 and `Handle`'s parameters), `src/Meshstead.Web/Admin/AgentPlatformPrompt.cs:36`, the DI registration beside `ISandboxClient`'s
- Test: `tests/Meshstead.Core.Tests/PlatformPromptTests.cs`, `tests/Meshstead.Core.Tests/SandboxShapeTests.cs` (new)

**Interfaces:**
- Produces: `public interface ISandboxShape { ValueTask<bool> MicroVmContainersAsync(CancellationToken ct); }`; `SandboxShape(ISandboxClient client, TimeProvider time)`, singleton: true when the last status had `Isolation == SandboxIsolation.MicroVm` and `Machine?.GuestCompose == true` (an older guest, which has only `ImageHasContainers`, keeps today's texts); asks at most every 5 minutes, one refresh at a time (callers during a refresh get the last answer), with its own 2 s deadline (a linked token: the caller's cancellation still throws, the deadline does not); after a failure it keeps the last answer (false before any) and tries again after 30 s.
- `PlatformPrompt.For(…, bool machineContainers = false, bool microVmContainers = false)`: `microVmContainers` → the workspace block with `ContainersMicroVm` (constant, exact copy in Global Constraints), whatever `machineContainers`; else today's behaviour.
- `PromptBuilder.Build(…, bool microVmContainers = false)` passes it through.

- [ ] **Step 1: Failing tests:** `PlatformPromptTests.Under_microVMs_every_workspace_block_says_containers_run` (agent flag false and true → block contains `ContainersMicroVm`, not `ContainersOff`/`ContainersOn`; `microVmContainers: false` → today's two texts unchanged). `SandboxShapeTests`: `It_follows_the_status_and_asks_again_after_five_minutes` (a fake client: microvm+label → true; at 4:59 no second call; at 5:00 a containers status → false) and `It_keeps_the_last_answer_when_the_sandbox_is_away` (true, then the client throws `SandboxUnavailableException` → still true, and no second call before 30 s; a fresh shape whose first call throws → false; a microvm status with `GuestCompose: false` → false).
- [ ] **Step 2:** `dotnet test --project tests/Meshstead.Core.Tests --filter-class "*PlatformPromptTests*"` and `"*SandboxShapeTests*"` → FAIL (missing members).
- [ ] **Step 3:** Implement; `DecideNextHandler.Handle` takes `ISandboxShape` (method injection, as its other services) and passes `await shape.MicroVmContainersAsync(ct)`; the admin preview does the same.
- [ ] **Step 4:** Same filters → PASS; then full Core and Web suites on APPSVR2 (`remote-test.sh`) → PASS (Web's fake sandbox client: `SandboxShape` false unless a test says otherwise, so pinned prompt tests are unchanged). Commit `feat: under microVMs the agent is told containers run`.

### Task 3: The admin checkbox under microVMs

**Files:**
- Modify: `web/src/features/admin/pages/AgentsPage.vue` (the containers checkbox, beside `containersRefusal` at :196-207)
- Test: `web/tests/AgentsPage.spec.ts`

**Interfaces:**
- Consumes: the page's existing sandbox status query (`SandboxView`: `isolation`, `machine.imageHasContainers`).
- Produces: `alwaysOn = view.isolation === 'microvm' && view.machine?.guestCompose === true` (`MachineView` gains `guestCompose: boolean` in `api.ts` and in the C# projection, `AdminSandbox.cs:64`; the test fixtures set it); then the checkbox renders checked and disabled independently of the form draft, the note reads the Global Constraints copy in place of today's warning paragraph and refusal line, and save omits `containers` from the PUT (`UpdateAgent` keeps the stored flag when it is absent, `UpdateAgent.cs:131`), so a stale form cannot untick it.

- [ ] **Step 1: Failing test** `under microVMs the containers box is always on and saving keeps the stored flag`: status `isolation: 'microvm'`, `imageHasContainers: true`, agent `containers: false` → box checked and disabled, note text exact; edit the soul, save → the PUT body has no `containers` key. And with `isolation: 'containers'` the box is today's (unticked, enabled).
- [ ] **Step 2:** `pnpm vitest run tests/AgentsPage.spec.ts` → FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Same → PASS; full Vue suite and `pnpm typecheck` on APPSVR2 → PASS. Roadmap: item 2 of 5a "DONE (PR …)" with what was left for later (rooms without root; approach B). Commit `feat(web): the containers box says always on under microVMs`.

## Codex review (2026-11-27) and rulings

1. Guest build lists miss new files: taken (Task 1 Files).
2-5. Rewriting the compose file breaks paths, env files, `extends`, interpolation, names and links: taken by changing the design of the wrapper. podman-compose reads the caller's files unchanged; a `--podman-path` shim turns its networking into the machine's (Task 1 Interfaces). `--project-directory` becomes a `cd`; `hostname` and aliases become `--add-host` names.
6. `no_proxy` and BusyBox `wget`: taken (the shim sets `no_proxy`/`NO_PROXY` with the names; the probe uses `wget -Y off`; https egress from a running container added).
7. Rows use `StubCore`, not the real guard: partly taken. A refused-host row and a push-destination check are added; the guard's policy and the network switch are the core's, unchanged here and tested there. Cost if wrong: a container-specific bypass of the guard would not be caught by these rows, but containers have no network but the machine's loopback, the same as every command.
8. Two stores, and native overlay on an overlayfs root may be refused: taken (both stores built with copy-up and whiteout; the fallback covers both, with symlink checks).
9. `ps` lists stopped containers, plain `depends_on` races, rootful cgroups: taken (health-gated dependency, `--filter status=running`, `guest-busy` before and after `down`, a rootful container counted).
10. `MESHSTEAD_TEST_NETWORK` not forwarded; `PinnedAlpine.Load` needs a working Podman: taken (helper forwards it, 0 skipped; root-off row stages the archive with a root-on control).
11. `ISandboxShape` in Tools crosses a project boundary: taken (interface in Core; registration for both cases; direct callers updated; `--project`).
12. Old guests already carry `meshstead.containers`: taken (a guest-only `meshstead.guest-compose` label and `MachineInfo.GuestCompose`; one refresh at a time, failure back-off, own deadline).
13. Sending the baseline can untick a newer flag: taken (omit `containers` under microVMs).

Round 2 (on the shim design): the `config` pre-pass misparses (`up config`) and misses `extends` names; `cd` breaks `-f` paths; argv filtering can corrupt the application's command and conflicts with `--no-hosts`; a later caller `--in-pod=true` wins; BusyBox `wget` cannot do https through the proxy; `$GREETING` is expanded too early; `NO_PROXY` was overwritten; `guestCompose` projection and fixtures missing; the fallback must not edit the shared `guest-init`. All taken: the wrapper now patches podman-compose 1.3.0 in process (one resolved model, rewrite before the image only, `in_pod` forced after parsing, `no_proxy` merged, a version check that refuses any other version), `--project-directory` is refused with a sentence, and the rows use `curl`, `$$`, two `-f` files from a parent folder, `extends`, and a caller `--in-pod=true`. Round 2 item 6 (real-guard rows): recorded as a change of test scope for the owner. `compose exec` reapplying a service's own `NO_PROXY`: accepted (an exec that sets its own wins, as the caller asked).
