# Containers in microVMs (T12) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** An agent in a microVM workspace with sudo can run a project's compose stack as written (services by name) and build, run and push images, through the guard, and every text says so truthfully.

**Architecture:** Guest-image-only changes (`deploy/vm/`): an overlay `storage.conf`, a `docker` shim over `podman`, and a compose wrapper that asks podman-compose for the merged config, rewrites every service onto the machine's network with every service name mapped to `127.0.0.1`, and runs it with no pod. The core learns "this sandbox is microVM with containers" from the sandbox status it already serves, cached, and the workspace block and the admin checkbox follow it. The container backend is untouched.

**Tech Stack:** bash and python3 (PyYAML, already a podman-compose dependency) in the guest; .NET 10 (xUnit v3 + Shouldly, KVM rows); Vue 3 + vitest.

**Spec:** `docs/superpowers/specs/2026-11-27-containers-in-microvms-design.md` (approved by the owner 2026-11-27).

## Global Constraints

- No change to the container backend: `deploy/workspace/containers/*`, `deploy/sandbox-runtime.Dockerfile` and the Seal golden files stay byte for byte.
- Nothing weakens the wall: no device, no host access, no network interface in the guest, no path around the guard.
- Guest files the agent must not change live in the root-owned lower (`/usr/bin`, `/etc`), never `/usr/local/bin` (the agent may own it in rooms).
- No pods: podman-compose runs with `--in-pod false`; Podman's catatonit stays out of its view (`guest-busy` unchanged).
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
- Modify: `deploy/vm/guest-root.Dockerfile` (after the `FROM ${RUNTIME_IMAGE}` stage's copies, as root)
- Modify: `README.md` ("Containers in an agent's machine": the microVM paragraph; "The workspace": sudo bullet)
- Test: `tests/Meshstead.Sandbox.MicroVm.Tests/VmContainersTests.cs` (new, `[Collection("kvm")]`, `VmRig.KvmAsync` + `StubCore` as `VmEgressTests.apt_pip_and_npm_go_through_the_proxy` does)

**Interfaces:**
- Produces: in the guest, `/etc/containers/storage.conf` = `driver = "overlay"` with the runtime image's `rootless_storage_path` unchanged; `/usr/bin/docker` (`compose` → `/usr/bin/docker-compose`, else `exec podman "$@"`); `/usr/bin/docker-compose` and `/usr/bin/podman-compose` → `/usr/bin/meshstead-compose`; Debian's podman-compose moved aside with `dpkg-divert --rename --divert /usr/bin/podman-compose.real /usr/bin/podman-compose`.
- `meshstead-compose [global options] <command> [args]`: keeps the caller's `-f/--file`, `-p/--project-name`, `--project-directory`, `--env-file`; runs `podman-compose.real <those> config`, loads the YAML, and for every service sets `network_mode: host`, deletes `networks`, `ports`, `links`, `network_mode` of its own, and sets `extra_hosts` to every service name, `container_name` and `hostname` in the project as `<name>:127.0.0.1` (its own `extra_hosts` kept, the mapping added); drops the top-level `networks`; writes the result to `$XDG_RUNTIME_DIR/meshstead-compose/<project>.yaml` (mode 0600; `/tmp` when unset); then `exec podman-compose.real --in-pod false -p <project> --project-directory <dir> -f <that file> <command> [args]`. A `config` failure is passed through with its exit code and output. `--version`/`version` passes through untouched.

- [ ] **Step 1: Failing KVM rows** in `VmContainersTests`, each behind the network switch:
  - `a_person_machine_pulls_builds_and_runs_through_the_guard`: in a Person machine, `podman info --format '{{.Store.GraphDriverName}}'` prints `overlay`; `docker pull docker.io/library/alpine:3.20`; a Containerfile `FROM docker.io/library/alpine:3.20` / `RUN apk add --no-cache jq` / `RUN jq --version > /v` built with `docker build -t localhost/t12 .`; `docker run --rm localhost/t12 cat /v` prints `jq-`. Asserts: each step exits 0; the core's hosts include `registry-1.docker.io` and `dl-cdn.alpinelinux.org`; every preamble carries the machine's key; `rig.Audit()` empty.
  - `a_room_machine_with_root_runs_containers`: the same pull and `docker run --rm … echo room-ok` in a Room machine (RoomRoot default on): prints `room-ok`.
  - `a_compose_stack_runs_as_written`: a compose file with a top-level `networks: {backend: {}}`; `db` (alpine, `container_name: pg`, `networks: [backend]`, `ports: ["5432:5432"]`, an nc loop answering HTTP on 5432 as the spike did); `web` (`depends_on: [db]`, `networks: [backend]`, wgets `http://db:5432/` and `http://pg:5432/` and exits). `docker compose -p t12 up --abort-on-container-exit --exit-code-from web` exits 0 and prints the answer twice; then `docker compose -p t12 up -d db`, `docker compose -p t12 ps` lists `pg`, `podman pod ps -q` prints nothing, `docker compose -p t12 down` exits 0 and `podman ps -aq` prints nothing; `command -v podman-compose docker-compose` both resolve to `/usr/bin/`.
  - `a_refused_registry_is_refused`: with a `StubCore` that refuses `registry-1.docker.io` (as `a_refused_host_is_a_403_with_the_sentence` refuses), `docker pull` exits non-zero and no other host was reached.
- [ ] **Step 2:** `remote-test-vm.sh <wt> tests/Meshstead.Sandbox.MicroVm.Tests --filter-class "*VmContainersTests"` with `MESHSTEAD_TEST_NETWORK=1` → the driver row FAILS (`vfs`), compose FAILS (netavark bridge), docker not found.
- [ ] **Step 3:** Write the three files and the Dockerfile lines (copy `0644`/`0755`, `root:root`; `dpkg-divert` as above). If the build row fails on the overlayfs root (copy-up, whiteouts), apply the spec's fallback in `deploy/vm/guest-init` (a `containers/` folder of the layer disk, beside `upper/`, bound `nosuid,nodev` over `/var/lib/meshstead-containers/storage` before the layer is detached) and record it as a ruling.
- [ ] **Step 4:** Same command → all four PASS. Then the whole MicroVm project and `tests/Meshstead.Sandbox.Containers.Tests` (golden files unchanged) → PASS.
- [ ] **Step 5:** One KVM row in `VmLifecycleTests` beside `a_room_has_root_unless_it_is_turned_off`: with `RoomRoot` off, `podman run --rm docker.io/library/alpine:latest true` (alpine loaded as `PinnedAlpine.Load`) fails, confirming the spec's "no containers in rooms without root". Run, PASS.
- [ ] **Step 6:** README: the microVM sentence of "Containers in an agent's machine" says what the spec's Goals 2-5 give and that rooms with room root off have none; the `vfs`, `-p`, `network_mode: host` lines are scoped to the container backend. Commit `feat(sandbox): containers in microVMs run as on a normal machine`.

### Task 2: The agent is told the truth

**Files:**
- Create: `src/Meshstead.Tools/Sandbox/SandboxShape.cs`
- Modify: `src/Meshstead.Agent/Turns/PlatformPrompt.cs`, `src/Meshstead.Agent/Turns/PromptBuilder.cs:131-160`, `src/Meshstead.Agent/Turns/DecideNextHandler.cs` (the `Build` call at :277 and `Handle`'s parameters), `src/Meshstead.Web/Admin/AgentPlatformPrompt.cs:36`, the DI registration beside `ISandboxClient`'s
- Test: `tests/Meshstead.Core.Tests/PlatformPromptTests.cs`, `tests/Meshstead.Core.Tests/SandboxShapeTests.cs` (new)

**Interfaces:**
- Produces: `public interface ISandboxShape { ValueTask<bool> MicroVmContainersAsync(CancellationToken ct); }`; `SandboxShape(ISandboxClient client, TimeProvider time)`, singleton: true when the last status had `Isolation == SandboxIsolation.MicroVm` and `Machine.ImageHasContainers`; asks the sandbox at most every 5 minutes, with a 2 s timeout; on failure keeps the last answer (false before any).
- `PlatformPrompt.For(…, bool machineContainers = false, bool microVmContainers = false)`: `microVmContainers` → the workspace block with `ContainersMicroVm` (constant, exact copy in Global Constraints), whatever `machineContainers`; else today's behaviour.
- `PromptBuilder.Build(…, bool microVmContainers = false)` passes it through.

- [ ] **Step 1: Failing tests:** `PlatformPromptTests.Under_microVMs_every_workspace_block_says_containers_run` (agent flag false and true → block contains `ContainersMicroVm`, not `ContainersOff`/`ContainersOn`; `microVmContainers: false` → today's two texts unchanged). `SandboxShapeTests`: `It_follows_the_status_and_asks_again_after_five_minutes` (a fake client: microvm+label → true; at 4:59 no second call; at 5:00 a containers status → false) and `It_keeps_the_last_answer_when_the_sandbox_is_away` (true, then the client throws `SandboxUnavailableException` → still true; a fresh shape whose first call throws → false).
- [ ] **Step 2:** `dotnet test tests/Meshstead.Core.Tests --filter-class "*PlatformPromptTests*"` and `"*SandboxShapeTests*"` → FAIL (missing members).
- [ ] **Step 3:** Implement; `DecideNextHandler.Handle` takes `ISandboxShape` (method injection, as its other services) and passes `await shape.MicroVmContainersAsync(ct)`; the admin preview does the same.
- [ ] **Step 4:** Same filters → PASS; then full Core and Web suites on APPSVR2 (`remote-test.sh`) → PASS (Web's fake sandbox client: `SandboxShape` false unless a test says otherwise, so pinned prompt tests are unchanged). Commit `feat: under microVMs the agent is told containers run`.

### Task 3: The admin checkbox under microVMs

**Files:**
- Modify: `web/src/features/admin/pages/AgentsPage.vue` (the containers checkbox, beside `containersRefusal` at :196-207)
- Test: `web/tests/AgentsPage.spec.ts`

**Interfaces:**
- Consumes: the page's existing sandbox status query (`SandboxView`: `isolation`, `machine.imageHasContainers`).
- Produces: `alwaysOn = view.isolation === 'microvm' && view.machine?.imageHasContainers === true`; then the checkbox is checked and disabled, the note reads the Global Constraints copy, the refusal line is hidden, and save sends the stored `containers` value (the baseline), never the shown one.

- [ ] **Step 1: Failing test** `under microVMs the containers box is always on and saving keeps the stored flag`: status `isolation: 'microvm'`, `imageHasContainers: true`, agent `containers: false` → box checked and disabled, note text exact; edit the soul, save → the PUT body has `containers: false`. And with `isolation: 'containers'` the box is today's (unticked, enabled).
- [ ] **Step 2:** `pnpm vitest run tests/AgentsPage.spec.ts` → FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Same → PASS; full Vue suite and `pnpm typecheck` on APPSVR2 → PASS. Roadmap: item 2 of 5a "DONE (PR …)" with what was left for later (rooms without root; approach B). Commit `feat(web): the containers box says always on under microVMs`.
