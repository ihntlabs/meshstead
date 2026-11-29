# The simple install Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** `sudo deploy/setup.sh` then `cd deploy && docker compose up -d` gives a working Meshstead with microVM workspaces, with no host
account, no host Podman, no cgroup delegation and no boot unit; the container backend becomes an opt-in compose file.

**Architecture:** The root image is built with plain `docker build` (a builder stage runs `mkfs.ext4 -d`) and copied out by a
`docker run` as the sandbox's user number. The sandbox's data moves to one host folder owned by that number. The Podman settings
leave the neutral settings for the container backend's own. `auto` gains a third outcome, no backend. Caddy is an opt-in HTTPS file.

**Tech Stack:** bash, Docker Engine + Compose v2 (legacy builder: no buildx), Dockerfile, .NET 10 (sandbox host), xUnit + Shouldly.

**Spec:** `docs/superpowers/specs/2026-11-28-simple-install-design.md`

## Global Constraints

- x86_64 only. Engines: Docker, or rootful Podman (`podman.socket` as root) with Compose v2 pointed at it. Nothing needs
  `docker build --output`, buildx or BuildKit-only syntax: **no `COPY --chmod`/`--chown` in a Dockerfile the default path builds**
  (the legacy builder rejects `--chmod`), image builds run with `DOCKER_BUILDKIT=0` in tests of the legacy path, and no compose
  spelling only Docker accepts (no `!reset`).
- The sandbox's data folder: `MESHSTEAD_SANDBOX_DIR`, default `/var/lib/meshstead/sandbox`, mode 0700, owned by
  `MESHSTEAD_SANDBOX_UID:GID`, default `10002:10002`. The parent (`/var/lib/meshstead`) is root's, 0755, made by root; only the
  sandbox folder itself is made by root with `mkdir` + `chown` when missing (refused if it exists as a link, a file or another owner),
  and everything below it by that number. **Use `setpriv --reuid=<uid> --regid=<gid> --clear-groups`, not `sudo -u '#<uid>'`**:
  sudo refuses a number no account has. UID or GID 0, or the installing user's own (`SUDO_UID`), is refused, set or not.
- What the sandbox number runs (`fetch.sh`, `versions.env`, a `--from` folder) is staged into a temporary folder it can read: after
  setup, `deploy/` is 0700.
- The sandbox's mounts under the default compose: the sandbox folder at `/run/meshstead-egress` and `/etc/localtime` read-only,
  nothing else; both long form with `create_host_path: false`. The seal tests pin it; they are updated, never loosened.
- `deploy/.env`: a value already set is never replaced, except `MESHSTEAD_KVM_GID` when `/dev/kvm`'s group changed. (An edited
  `MESHSTEAD_SANDBOX_LIMIT_MB` is kept; it is written only when unset.) `COMPOSE_FILE` is setup's to reconcile: it holds
  `compose.yaml`, then `compose.microvm.yaml` exactly when KVM is usable, then `compose.https.yaml` when a domain is set, then
  any other entries the operator added, in their order; `compose.containers.yaml` with `compose.microvm.yaml` is refused. Owned by the user who ran sudo (`SUDO_UID`), mode 0600; `deploy/` mode 0700.
- `auto`: microVMs when every check passes; with no `/dev/kvm` in the service, no backend; with `/dev/kvm` and a failing check,
  exit non-zero (Docker retries). `containers` only when set. `microvm` unchanged.
- Setup never changes groups or accounts, stops or starts no container, and never prints a secret.
- Container backend: frozen. Its code changes only where this plan moves its settings.
- Every sentence that says `deploy/vm/setup.sh` or `deploy/build-runtime.sh` (doctor, `RootImage.Outdated`, `BackendSelection`,
  README) says `deploy/setup.sh`.

## Review Focus

1. A re-run after the operator edited a value (memory, the URL) keeps the edit and reports "already as it should be". Task 6.
2. An existing install with `MESHSTEAD_EGRESS_DIR` set and no `MESHSTEAD_SANDBOX_DIR` (APPSVR2): setup writes
   `MESHSTEAD_SANDBOX_DIR` to that folder and its uid/gid to the existing `MESHSTEAD_SANDBOX_UID/GID`, moves nothing. Task 6.
3. User number 10002 already belongs to an account on the host: setup stops with a sentence naming it and `MESHSTEAD_SANDBOX_UID`,
   unless that value was set explicitly. Task 6.
4. `--domain` while ports 80 or 443 are in use: setup stops, naming the port, before writing `.env`. Task 6.
5. Setup run without sudo: one sentence, nothing written. Task 6.

---

### Task 1: Spike: the root image through Docker (throwaway; result decides Task 2's route)

**Files:** none committed but the ledger line.

- [ ] **Step 0:** Copies of both Dockerfiles with each `COPY --chown=0:0 --chmod=M` replaced by `COPY` + `RUN chown 0:0 … && chmod M …`
  (Task 2 makes the same change for real). All builds below with `DOCKER_BUILDKIT=0`.
- [ ] **Step 1:** On APPSVR2 as `jeff`, in a scratch folder: `docker build` `deploy/sandbox-runtime.Dockerfile` as
  `meshstead-sandbox-runtime:spike`, `deploy/vm/guest-root.Dockerfile` `FROM` it as `meshstead-guest-root:spike` (the context
  `build-runtime.sh` tars today), then a builder Dockerfile: `FROM` the guest image `AS guest`; `FROM` a pinned Debian with
  `e2fsprogs`; `COPY --from=guest / /rootfs`; `RUN mkfs.ext4 … -d /rootfs root.img` with `build-root.sh`'s exact options and sizing
  (`-b 4096 -I 256 -N <inodes>` and the explicit `<size_kb>k`, computed from `/rootfs`), then check free blocks and inodes are left.
- [ ] **Step 2:** `docker run --rm` the builder to copy `root.img` out; run `build-root.sh`'s two `debugfs` capability checks on it.
  Expected: both capabilities `0100000280…` and `0100000240…`.
- [ ] **Step 3:** Compare with the live `root.img`: a full metadata listing of both (path, uid, gid, mode, and every xattr name, via
  `debugfs` `rdump` into a user namespace or `e2ls`-style walk); differences other than timestamps and the files this branch changed
  are a failure. Then boot it: copy it into a scratch kit `meshstead-vmtest` can read and run the boot and the rootless container rows
  (Task 2, Step 4's command, filtered to `*boots*` and `*a_person_machine_pulls_builds_and_runs*`).
- [ ] **Step 4:** If Step 2 or 3 fails, retry with the `docker save` route (the builder applies the layer tars with an OCI-aware
  unpacker that honours whiteouts, e.g. `umoci`/`skopeo`+`umoci` pinned); if that fails
  too, `setcap cap_setuid=ep /rootfs/usr/bin/newuidmap` and `cap_setgid=ep …newgidmap` in the builder before `mkfs` (spec's call).
- [ ] **Step 5:** Ledger: `Task 1: Ruling: route = <copy-from | save | setcap> — <evidence>`. Remove the spike images.

### Task 2: Build the runtime, guest and root images with Docker

**Files:**
- Modify: `deploy/sandbox-runtime.Dockerfile`, `deploy/vm/guest-root.Dockerfile`: no `COPY --chown/--chmod` (Task 1, Step 0's form,
  same modes).
- Create: `deploy/vm/root-image.Dockerfile` (the builder from Task 1's route; its last stage holds `/out/root.img` and `root.json`;
  `root.json`'s `imageId` is the guest image's 64 hex digits, `sha256:` stripped, as `RootImage` requires)
- Create: `deploy/vm/build-images.sh` (replaces `build-runtime.sh` on the default path)
- Move: `deploy/build-runtime.sh` → `deploy/containers/build-runtime.sh` (frozen; container backend only; drop its microVM half)
- Modify: `deploy/vm/build-root.sh` (keeps the `debugfs` checks as a function the builder stage runs; no Podman)
- Modify: `tests/Meshstead.Sandbox.MicroVm.Tests/KvmFixture.cs`: with `MESHSTEAD_TEST_ROOT_IMAGE` (a folder holding `root.img` +
  `root.json`), the kit uses those and the fixture asserts `root.json`'s `imageId` is what booted; without it, the kit builds as today
  in the test account's rootless Podman, by calling `deploy/vm/build-root.sh`, which keeps a Podman mode for that (test-only, named so).
- Modify: `.superpowers/remote-test-vm.sh` (the owner's helper, outside the repo): forward `MESHSTEAD_TEST_ROOT_IMAGE`.
- Test: `tests/Meshstead.Sandbox.MicroVm.Tests/DeployScriptTests.cs`

**Interfaces:**
- Produces: `deploy/vm/build-images.sh <sandbox-dir> [--from <dir>]`, run as root by setup. Builds `meshstead-sandbox-runtime:local`,
  `meshstead-guest-root:local` and the builder with `$engine build` (`docker` or `podman`, from `MESHSTEAD_ENGINE`); runs `fetch.sh` into `<sandbox-dir>/vm` as the sandbox number
  (setpriv); copies `root.img`/`root.json` with `docker run --rm --network none --user <uid>:<gid> -v <sandbox-dir>/vm/shared:/dest`
  to `.partial` then renames. Exit 0 and last line `build-images.sh: <dir>/vm/shared/root.img from <id12>`.

- [ ] **Step 1: Tests** (the existing rig, with a stand-in `docker` on its PATH that records its arguments):
  `build_images_builds_runtime_guest_and_root_with_docker_in_that_order`, `build_images_copies_out_as_the_sandbox_number`
  (the recorded `docker run` has `--user 10002:10002`, `--network none` and the `/dest` mount),
  `build_images_never_calls_podman` (a stand-in `podman` that fails the run if called). Delete the three `build_runtime_*` rows that
  cover the microVM half; keep `build_runtime_on_a_container_only_install_builds_the_runtime_image_only` against the moved script.
- [ ] **Step 2:** Run `remote-test-vm.sh <wt> tests/Meshstead.Sandbox.MicroVm.Tests --filter-class "*DeployScriptTests"`. Expected:
  the three new rows FAIL (no script).
- [ ] **Step 3:** Write the Dockerfile, the script and the move. The image's `root.json` keeps today's fields
  (`imageId`, `labels`, `env`).
- [ ] **Step 4:** Same run: PASS. Then on APPSVR2 build a root image with the script (as root, `sudo`) into a scratch sandbox folder,
  copy `root.img` and `root.json` into a scratch kit owned by `meshstead-vmtest`, and run
  `MESHSTEAD_TEST_NETWORK=1 MESHSTEAD_TEST_ROOT_IMAGE=<path> remote-test-vm.sh <wt> tests/Meshstead.Sandbox.MicroVm.Tests --filter-class "*VmContainersTests" --filter-class "*VmLifecycleTests"`.
  Expected: 0 failed (the rootless and rootful container rows prove the file capabilities).
- [ ] **Step 5: Commit.**

### Task 3: The Podman settings leave the neutral settings

**Files:**
- Create: `src/Meshstead.Sandbox.Containers/ContainerSettings.cs`: `public sealed class ContainerSettings` with `Endpoint`,
  `SharedDirectory`, `SharedDirectoryOnHost`, `EgressDirectoryOnHost`, bound from the same `Sandbox` section (env names unchanged:
  `Sandbox__Endpoint` …), registered and validated only in `AddEngineRunner`.
- Modify: `src/Meshstead.Sandbox.Abstractions/SandboxSettings.cs` (remove those four), `src/Meshstead.Sandbox/SandboxHost.cs`
  (the `Endpoint` validation moves to the engine runner's registration), `src/Meshstead.Sandbox/Egress/EgressSettings.cs` (the
  Podman-folder nesting check `NestsWithPodman` moves to a container-backend validator), `ContainersDoctor.cs`, `IEngineInfo.cs`,
  `ContainerEgressPlacement`, `src/Meshstead.Sandbox/Egress/EgressSockets.cs:48` (reads the moved host path: it gets it from the
  placement), `src/Meshstead.Sandbox/Containers/ContainerSandboxRunner.cs:32` (passes `ContainerSettings` to `ContainersDoctor`).
  The host-path and nesting checks keep their sentences, in the container registration. `ProfileFile` is unchanged (it gets resolved paths).
- Modify: `src/Meshstead.Sandbox.MicroVm/MicroVmDoctor.cs:121`: the "engine socket is reachable" check looks at the whole fixed
  folder `/run/podman` (`MicroVmDoctor.EngineFolder`: any socket in it fails), not a setting.
- Test: `tests/Meshstead.Sandbox.Tests/BackendLayoutTests.cs`, the existing egress-settings and doctor tests.

- [ ] **Step 1: Test** `the_neutral_settings_name_no_container_engine_setting`: `typeof(SandboxSettings).GetProperties()` names none
  of `Endpoint`, `SharedDirectory`, `SharedDirectoryOnHost`, `EgressDirectoryOnHost`; and `ContainerSettings` is in the container
  backend's assembly.
- [ ] **Step 2:** Run `remote-test.sh <wt> tests/Meshstead.Sandbox.Tests --filter-method "*name_no_container_engine*"`. Expected: FAIL.
- [ ] **Step 3:** Move them; existing tests that set these on `SandboxSettings` set them on `ContainerSettings`.
- [ ] **Step 4:** Run Sandbox, Sandbox.Containers and MicroVm (fake) suites. Expected: 0 failed.
- [ ] **Step 5: Commit.**

### Task 4: `auto` without KVM: no backend

**Files:**
- Modify: `src/Meshstead.Sandbox/BackendSelection.cs`: `BackendChoice(BackendKind Kind, string Reason)` with
  `enum BackendKind { MicroVm, Containers, None }`; `Decide(string backend, string? problem, bool kvmGiven)`; `ChooseAsync` passes
  `File.Exists(settings.KvmDevice)` (new `SandboxSettings.KvmDevice`, default `/dev/kvm`, for tests).
  Rule: `containers` → Containers; no problem → MicroVm; `microvm` + problem → throw; `auto` + problem + kvmGiven → throw (exit,
  Docker retries); `auto` + problem + no KVM → None with the sentence
  `No KVM here (/dev/kvm is not given to the sandbox), so workspace tools are off. Meshstead runs everything else.` when the problem
  is the missing device, else the doctor's sentence.
- Create: `src/Meshstead.Sandbox/NoBackendRunner.cs`: an `ISandboxRunner` whose status is `ImagePresent: false`, warnings `[reason]`,
  isolation null, the current `SandboxProtocol.Current`. `SandboxHost` registers it in a third branch with **no** engine, egress
  placement for containers, idle reaper or backup scheduler (an egress placement that makes no sockets).
- Modify: `src/Meshstead.Sandbox/SandboxApi.cs:47`: when the choice is `None`, every workspace route answers 503 with
  `{"error":"<reason>"}` before any work (before `SetMachineFlag`). `src/Meshstead.Tools/Sandbox/SandboxClient.cs:308`: a 503 with a
  body surfaces that sentence to the agent's tool result.
- Modify: `src/Meshstead.Sandbox.MicroVm/MicroVmDoctor.cs:64`: the device check comes first, so "no `/dev/kvm`" is the reported problem
  when the device is missing (not the VM folder).
- Modify: `SandboxHost.AddRunner` (the third branch), `BackendSelection.DoctorFailed`'s and the doctor's sentences that say
  `deploy/vm/setup.sh` now say `deploy/setup.sh`.
- Test: `tests/Meshstead.Sandbox.Tests/BackendSelectionTests.cs`, one row in `tests/Meshstead.Sandbox.Tests/Api/SandboxApiTests.cs`,
  `BackendRegistrationTests` (the `None` branch registers no engine, reaper or scheduler), one row in `SandboxClientTests` (the 503 sentence).

- [ ] **Step 1: Tests:** `auto_without_kvm_runs_no_backend_and_says_why` (`Kind == None`, `Reason` the sentence above);
  `auto_with_kvm_and_a_failing_check_stops_the_start` (throws the doctor's sentence); replace the old "auto falls back to
  containers" row; `containers_is_chosen_only_when_set` stays. API row: `with_no_backend_status_says_why_and_a_run_is_refused`
  (status warnings contain the sentence, `imagePresent` false; a run answers 503 with it).
- [ ] **Step 2:** Run those. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run the Sandbox suite and, on the core side, the Web suite (the admin page reads the status). Expected: 0 failed.
- [ ] **Step 5: Commit.**

### Task 5: Compose: the default, microVM, containers and HTTPS files

**Files:**
- Modify: `deploy/compose.yaml`: sandbox `user: ${MESHSTEAD_SANDBOX_UID:-10002}:${MESHSTEAD_SANDBOX_GID:-10002}`; mounts only
  `${MESHSTEAD_SANDBOX_DIR:-/var/lib/meshstead/sandbox}` → `/run/meshstead-egress` and `/etc/localtime`; drop `MESHSTEAD_PODMAN_DIR`,
  `Sandbox__Endpoint`, `SharedDirectory*`, `EgressDirectoryOnHost`.
- Modify: `deploy/compose.microvm.yaml`: drop the `/run/podman` shadow and `shared/empty`; the shared folder from
  `MESHSTEAD_SANDBOX_DIR`.
- Create: `deploy/compose.containers.yaml`: the Podman folder mount, `Sandbox__Endpoint`, `Sandbox__SharedDirectory*`,
  `Sandbox__EgressDirectoryOnHost`, `Sandbox__Backend: containers`, `user:` from the account's uid; a header that says frozen.
- Create: `deploy/compose.https.yaml` and `deploy/Caddyfile`: Caddy pinned by digest, publishing 80 and 443, volumes for its data
  and config, `reverse_proxy core:8080` (core's port inside the network), domain from `MESHSTEAD_DOMAIN`; a network `https` with subnet
  `${MESHSTEAD_HTTPS_SUBNET:-172.30.80.0/29}` and Caddy at `${MESHSTEAD_HTTPS_PROXY_IP:-172.30.80.2}`, the same variable setup writes into
  `Meshstead__Proxy__KnownProxies__0`. `core` joins that network. Core's own `8780` stays published as today (an existing proxy, such
  as APPSVR2's Traefik at `10.0.0.11:8780`, keeps working; no `!reset`).
- Test: `ComposeSealTests` (sandbox mounts), `ComposeOverrideTests`, new `tests/Meshstead.Sandbox.Containers.Tests/Seal/ContainersComposeTests.cs`
  and `tests/Meshstead.Sandbox.MicroVm.Tests/HttpsComposeTests.cs`.

- [ ] **Step 1: Tests:** `the_sandbox_mounts_only_its_folder_and_the_time_zone` (two mounts, both `CreatesHostPath: false`,
  localtime read-only); `the_merged_microvm_service_keeps_the_seal` (from `docker compose config` of `compose.yaml` +
  `compose.microvm.yaml` where Docker is available, else the parsed merge: exactly three mounts with the shared folder read-only,
  `read_only: true`, `cap_drop: [ALL]`, no `cap_add`, `no-new-privileges:true`, no `seccomp=unconfined`); `the_default_compose_names_no_podman_setting` (no `MESHSTEAD_PODMAN_DIR`, no `Sandbox__Endpoint` in any
  service); `the_containers_file_holds_the_podman_mount_and_its_settings_only`; `the_https_file_publishes_80_and_443_from_caddy_and_unpublishes_core`;
  update `ComposeOverrideTests` to the override without the shadow. Each also runs `docker compose config -q` with a stub `.env` where
  Docker is available (the existing pattern in `backup_retention_test`).
- [ ] **Step 2:** Run Containers and MicroVm (fake) suites for those classes. Expected: FAIL.
- [ ] **Step 3:** Write the files.
- [ ] **Step 4:** Same runs: PASS; full Containers suite 0 failed.
- [ ] **Step 5: Commit.**

### Task 6: `deploy/setup.sh`

**Files:**
- Create: `deploy/setup.sh` (spec's six steps, in order). Flags: `--url <https://…>`, `--domain <name>`, `--engine docker|podman`,
  `--from <dir>` (passed to `build-images.sh`), `--no-build` (tests). The engine: `docker info` answers → docker; else rootful
  Podman's socket `/run/podman/podman.sock` answers → podman (compose then runs with `DOCKER_HOST=unix:///run/podman/podman.sock`,
  which setup writes to `.env` as `DOCKER_HOST`); recorded as `MESHSTEAD_ENGINE`. `keys.sh init`'s output (the recovery key) passes
  straight to the terminal, never into a log or variable. `deploy/vm/setup.sh` becomes `exec "$(dirname "$0")/../setup.sh" "$@"` with one line
  saying it moved.
- Modify: `deploy/.env.example` (the new values, with the generated ones empty, and a header: run `sudo deploy/setup.sh`).
- Test: `tests/Meshstead.Sandbox.MicroVm.Tests/DeployScriptTests.cs` (move the old `setup.sh` rows to the new script; same rig with
  stand-ins for `docker`, `setpriv`, `ss`, `hostname`, `id`, `openssl`).

- [ ] **Step 1: Tests:**
  - `a_first_run_writes_every_value` (64-hex `POSTGRES_PASSWORD`, `MESHSTEAD_SANDBOX_TOKEN`, `MESHSTEAD_EGRESS_TOKEN`, each different;
    `MESHSTEAD_SANDBOX_DIR`, UID/GID 10002, `MESHSTEAD_HOST_ADDRESSES` from the stand-in `hostname -I` joined by commas, URL from `--url`;
    `.env` mode 0600 and owned by `SUDO_UID`).
  - `a_second_run_leaves_env_as_the_first_left_it` (byte-identical; output says already as it should be).
  - `an_edited_value_is_kept` (Review Focus 1).
  - `an_install_with_the_old_egress_folder_keeps_it` (Review Focus 2).
  - `a_taken_user_number_stops_setup_unless_it_was_set` (Review Focus 3).
  - `a_domain_with_a_busy_port_stops_before_anything_is_written` and `a_domain_adds_the_https_file_its_url_and_caddy_as_the_known_proxy` (`COMPOSE_FILE` ends `:compose.https.yaml`, URL `https://<domain>`, `Meshstead__Proxy__KnownProxies__0=172.30.80.2`) (Review Focus 4).
  - `without_sudo_nothing_is_written` (Review Focus 5).
  - `no_kvm_is_not_an_error_and_says_workspaces_are_off` (no microVM file in `COMPOSE_FILE`; summary says why).
  - `no_url_and_no_terminal_stops_with_how_to_pass_one`.
  - `the_folders_are_made_by_the_sandbox_number` (recorded `setpriv --reuid=10002`), and the existing link/stranger refusal rows.
  - `the_secrets_key_is_made_once` (stand-in `keys.sh` called with `init` only when no key exists).
  - `setup_starts_no_container` (no `docker compose up`, `start`, `run` other than the copy-out in `build-images.sh`).
  - `an_edited_limit_is_kept` (an operator's `MESHSTEAD_SANDBOX_LIMIT_MB` survives a run).
  - `compose_file_is_reconciled` (a stale `compose.microvm.yaml` is dropped on a run with no KVM; an operator's own entry is kept in
    place; `compose.containers.yaml` with KVM stops setup with a sentence).
  - `a_rerun_with_the_domain_accepts_its_own_caddy_on_80_and_443` (the stand-in `ss` shows the ports held by this project's Caddy).
  - `uid_zero_or_the_installers_own_is_refused` (also when set explicitly).
  - `podman_is_found_when_docker_is_not` and `engine_flag_wins` (`MESHSTEAD_ENGINE`, `DOCKER_HOST` written; builds call `podman`).
- [ ] **Step 2:** Run the class. Expected: the new rows FAIL.
- [ ] **Step 3:** Write the script. The summary's last lines: `Next: cd deploy && docker compose up -d`, then how to print the
  setup link; and, when the user who ran sudo cannot use `docker`, the two choices (the `docker` group, which is root-equivalent, or sudo).
- [ ] **Step 4:** Same run: PASS; `the_scripts_parse_and_are_executable` and shellcheck rows include `setup.sh` and `build-images.sh`.
- [ ] **Step 5: Commit.**

### Task 7: Docs

**Files:** `README.md` ("Deploying" and "The sandbox"), `docs/handoff/deployment-reference.md`, `docs/handoff/roadmap.md`.

- [ ] **Step 1:** README: "Install" first: what you need (x86_64 Linux, Docker with Compose v2, KVM for workspace tools), the two
  commands, what setup asks and makes, upgrading (pull, `sudo deploy/setup.sh`, `docker compose up -d`), no KVM, HTTPS (the file with
  `--domain`, your own proxy, or `tailscale serve`; passkeys need HTTPS everywhere but `http://localhost`). The eight container steps
  move to "The container backend (frozen)". Restore steps use `MESHSTEAD_SANDBOX_DIR` and run as the number
  (`sudo setpriv --reuid=… --regid=… --clear-groups …`). Remove the boot unit section from the default path. Rootful Podman: enabling
  `podman.socket`, Compose v2 against it, `podman-restart.service` for reboots; rootless is not supported yet (the design's blockers).
- [ ] **Step 2:** Deployment reference: the routine's step 4 runs `sudo deploy/setup.sh` (it rebuilds every image and the root);
  the boot unit section says it is gone after Task 8.
- [ ] **Step 3:** Roadmap: 5a.3 built; passwords next (owner, 2026-11-28).
- [ ] **Step 4: Commit.**

### Task 8: The full gate, then APPSVR2 (after merge, with the owner's word)

- [ ] **Step 1:** All suites on APPSVR2 (Core, Web, Sandbox, Sandbox.Containers, MicroVm with KVM and the network rows, Vue).
- [ ] **Step 2:** Owner merges. Deploy by the routine, with, before setup: check `.env` has UID and GID both `1002` and
  `MESHSTEAD_EGRESS_DIR` the folder the deployment reference names; copy `.env` to `deploy/.env.bak-<rev>` (0600) and the VM kit's
  `shared/` (root image, binaries) to `~/rollback/`. Then `sudo deploy/setup.sh`; compare old and new `.env` privately (a script that
  prints, per key, only "same", "changed", "added" or "removed", never a value); expected: only `MESHSTEAD_SANDBOX_DIR`, `MESHSTEAD_ENGINE`
  added and `MESHSTEAD_PODMAN_DIR` left unused. `docker compose up -d`; smoke list; the sandbox logs microVM chosen and the backup line.
- [ ] **Step 3:** With the owner's yes (host change): copy the boot unit to `~/rollback/`, disable and remove it. Do not reboot to test.
- [ ] **Step 4: The clean install is a gate** before the branch is called done, if the owner agrees to a throwaway VM with nested KVM on
  APPSVR2 (host change): once with Docker and once with rootful Podman: setup, up, setup link at `http://localhost:8780`, a workspace
  command, a second setup run changing nothing. Without that VM, say plainly that it was not done and what is unproven.

---

Codex round 1 (2026-11-28): 1 Critical (`COPY --chmod` breaks the legacy builder: Task 1 Step 0, Task 2's Dockerfile edits),
8 Important (prove the whole root filesystem and boot it before choosing; the KVM gate must test the new image; the sandbox folder's
parent and staging for the number; the `None` branch's registration, 503 and client; two missed settings consumers; the merged seal
and mixed overlays; Caddy's upstream and core's existing bind; setup's preservation rules and APPSVR2's checks), 1 Minor (the moved
script names in sentences and the README's restore). All taken, in the tasks above. Owner, same day: rootful Podman supported (Tasks 2,
6, 7, 8), rootless a follow-up.
