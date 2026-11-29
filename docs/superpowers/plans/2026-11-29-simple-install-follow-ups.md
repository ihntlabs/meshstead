# Simple install follow-ups Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Fix the ten deferred minors from the simple install (PR #237) that a person installing Meshstead would actually notice, on the same branch, before merge.

**Architecture:** Small edits to `deploy/setup.sh`, `deploy/vm/build-images.sh`, `deploy/compose.https.yaml`, `SandboxPage.vue` and the README, each with one or two tests in the existing rigs (DeployScriptTests' fake bin dir, HttpsComposeTests' `docker compose config`, the Vue page test). The remaining ~20 deferred minors are closed by one ledger ruling (test hygiene, style, unlikely edge cases).

**Codex round 1 (2026-11-29) folded in:** the lock moves to setup.sh, before `.env` is read, on the deploy folder itself (opened read-only, no truncation, no override); fd 9 closed across every `setpriv`; the two existing reconciliation tests that expected a silent drop become the refusal tests; UDP 443 is checked like TCP; the space check is named for what it covers (the archive in /var/tmp); the sweep owns by `$EUID` under an overridable work root; the admin's "Can't be reached" line says where the reason is; the README upgrade section is rewritten, not patched; `--url` refuses `$` only (the one character Compose rewrites), and the message no longer echoes the URL.

**Tech Stack:** bash, Docker Compose, xUnit + Shouldly, Vue 3 + Vitest.

**Spec:** `docs/superpowers/specs/2026-11-28-simple-install-design.md` (unchanged; these are fixes within it). The triage Jeff approved ("Do that", 2026-11-29) is the scope.

## Global Constraints

- Setup's rule stays: every refusal comes before anything is written, and ends "nothing was changed".
- Setup never prints a secret.
- No new settings in `.env` unless a task names one.
- Tests proportionate: one or two per rule, in the existing test files.
- Full suites run on APPSVR2 (`ssh jeff@10.0.0.11`).

## Review Focus

- A re-run of setup on a host where KVM worked before and `/dev/kvm` is missing right now (module not loaded after a kernel update): the install must not silently lose its workspaces.
- A `--url` holding `$`: Compose would expand it, so the core would start with a different address from the one typed.
- A build killed with SIGKILL (OOM, power loss) and run again: gigabytes in `/var/tmp` must not pile up run after run.
- Two `sudo deploy/setup.sh` at once (two terminals): the second must not corrupt the first's build.
- A browser on an HTTPS install trying HTTP/3 first.

---

### Task 1: setup.sh — one run at a time; refuse a silent loss of microVMs, and a `--url` Compose would rewrite

**Files:**
- Modify: `deploy/setup.sh` (after the root check at :32; `valid_url` at :45; the reconciliation at :258-274; the setpriv calls)
- Test: `tests/Meshstead.Sandbox.MicroVm.Tests/DeployScriptTests.cs`

- [ ] **Step 1: Tests (write/convert first)**
  - `a_url_with_a_dollar_is_refused`: `--url 'https://m.example.org/$HOME'` fails, stderr has "--url must be" and "nothing was changed" and not "$HOME"; no `.env` made.
  - Convert the no-KVM rows of `compose_file_is_reconciled` and `compose_file_entries_spelled_with_dot_slash_are_reconciled_too`: `compose.microvm.yaml` / `./compose.microvm.yaml` in COMPOSE_FILE with `/nonexistent/kvm` now fails, stderr has "/nonexistent/kvm is missing", "compose.microvm.yaml" and "nothing was changed", `.env` byte-identical.
  - `a_second_setup_while_one_runs_stops_and_changes_nothing`: the test holds `flock` on the scratch deploy folder (a `flock <deploy> sleep 30` process), runs setup; it fails with "another deploy/setup.sh is running", `.env` byte-identical.
- [ ] **Step 2: Run, expect FAIL** (URL accepted; overlay dropped; second run proceeds).
- [ ] **Step 3: Implement**
  - Lock: right after `deploy` is known and before `.env` is read: `exec 9<"$deploy"; flock -n 9 || die "another deploy/setup.sh is running for this install; wait for it to finish and run this again; nothing was changed."`; `export MESHSTEAD_SETUP_LOCKED=1` for build-images.sh. Every `setpriv` call gets `9<&-`.
  - `valid_url`: also false when the value contains `$`. Both messages (flag and prompt) drop the echoed URL and end "; nothing was changed.".
  - Reconciliation: entry name `compose.microvm.yaml` with `kvm_ok=0` → `die "COMPOSE_FILE in $env_file names compose.microvm.yaml, and $kvm_why. Workspaces ran in microVMs here, so setup stops rather than turn them off: fix KVM and run this again, or, to turn workspace tools off on purpose, remove compose.microvm.yaml from COMPOSE_FILE and run this again; nothing was changed."`
  - Domain port check (:219): also read `ss -Hlun` and refuse a UDP 443 not Caddy's (Caddy's own shows as `:443->443/udp` in its Ports).
- [ ] **Step 4: Run the DeployScriptTests class, expect PASS.**
- [ ] **Step 5: Commit** `deploy: setup runs one at a time, refuses a --url Compose would rewrite, and stops rather than lose microVMs to a missing /dev/kvm`

### Task 2: build-images.sh — one build at a time, no leftovers, room checked first

**Files:**
- Modify: `deploy/vm/build-images.sh` (:46-50 work dirs and trap; :84-90 save/build/rm)
- Test: `tests/Meshstead.Sandbox.MicroVm.Tests/DeployScriptTests.cs` (the fake `docker` in the rig answers `image inspect --format '{{.Size}}'`; add a fake `df` to the scratch bin where a test needs one)

- [ ] **Step 1: Write the failing tests**

```csharp
[Fact]
public async Task build_images_stops_before_saving_when_var_tmp_has_no_room()
// fake df prints an avail of 1 GiB; fake docker reports the guest image Size as 3 GiB.
// Fails; stderr names /var/tmp, the bytes needed and the bytes free; no "docker save" call.

[Fact]
public async Task a_failed_build_removes_the_builder_image()
// fake docker fails the `run --rm ... meshstead-root-builder:local` call.
// Fails; CallLines contains "docker image rm meshstead-root-builder:local" (from the EXIT trap).
```

- [ ] **Step 2: Run them, expect FAIL** (no size check; the trap removes only the folders).

- [ ] **Step 3: Implement**
  - **Lock:** `[ "${MESHSTEAD_SETUP_LOCKED:-}" = 1 ] || { exec 9<"$deploy"; flock -n 9 || die "a deploy/setup.sh is running; wait for it"; }` (the same lock setup holds; run alone, it takes it). The `setpriv` call gets `9<&-`.
  - **Leftovers:** work root `${MESHSTEAD_BUILD_TMP:-/var/tmp}`; work folder `mktemp -d -p "$root" meshstead-build.XXXXXX`, stage `mktemp -d -t meshstead-stage.XXXXXX`. Under the lock, first: `find "$root" "${TMPDIR:-/tmp}" -maxdepth 1 \( -name 'meshstead-build.*' -o -name 'meshstead-stage.*' \) -type d -user "$EUID" -exec rm -rf -- {} +` (only folders of the account running it: root's under sudo). The rig sets `MESHSTEAD_BUILD_TMP` and `TMPDIR` to scratch folders.
  - **Room for the archive:** after the guest image exists, `size` from `image inspect --format '{{.Size}}'`, `avail` from `df -B1 --output=avail "$root"`; need size + 1 GiB, else `die "<root> has N bytes free; the guest image's archive needs about M: free some and run this again"`. Only the archive's room is checked; the engine's store and the sandbox folder fail with the engine's own error, as now.
  - **Builder image:** EXIT trap also runs `"$engine" image rm meshstead-root-builder:local >/dev/null 2>&1 || true`; the separate `image rm` at the end goes.
- [ ] **Step 1b (extra test):** `old_work_folders_are_swept`: a `meshstead-build.old` folder with a file in the scratch work root is gone after a run.
- [ ] **Step 4: Run the new tests and the build-images rows, expect PASS.** shellcheck row for `vm/build-images.sh` stays green.

- [ ] **Step 5: Commit** `deploy: build-images takes a lock, sweeps its old work folders, checks /var/tmp's room, and always removes the builder image`

### Task 3: compose.https.yaml — publish 443/udp for HTTP/3

**Files:**
- Modify: `deploy/compose.https.yaml` (ports)
- Test: `tests/Meshstead.Sandbox.MicroVm.Tests/HttpsComposeTests.cs` (or wherever the https file's rendered ports are asserted)

- [ ] **Step 1: Failing assertion:** `the_https_file_publishes_80_and_443_from_caddy_and_core_only_on_localhost` expects `["80:80", "443:443", "443:443/udp"]` (and a DeployScriptTests row: a UDP 443 held by something else stops `--domain`).
- [ ] **Step 2: Run, expect FAIL.**
- [ ] **Step 3:** add `- "443:443/udp"`; update the file's header comment ("80 … and 443, TCP and UDP for HTTP/3").
- [ ] **Step 4: Run HttpsComposeTests, expect PASS.**
- [ ] **Step 5: Commit** `deploy: publish 443/udp, since Caddy offers HTTP/3`

### Task 4: SandboxPage — say what to run

**Files:**
- Modify: `web/src/features/admin/pages/SandboxPage.vue:20-29`
- Test: `web/tests/SandboxPage.spec.ts`

- [ ] **Step 1: Failing tests:** (a) `imagePresent: false`, `isolation: 'microvm'` shows "Connected, but the image the microVMs boot from is missing. Run sudo deploy/setup.sh again (see the README)."; (b) `reachable: false` shows the problem followed by " `docker compose logs sandbox` says why." (the usual case on a fresh microVM install whose root image is missing: the sandbox exits, so the core cannot reach it).
- [ ] **Step 2: Run, expect FAIL.**
- [ ] **Step 3:** both lines; the containers sentence stays for `isolation: 'containers'`.
- [ ] **Step 4: Run the spec, expect PASS.**
- [ ] **Step 5: Commit** `web: the admin's sandbox line says what to run`

### Task 5: README — the install a new person follows

**Files:** Modify: `README.md` (no tests; docs)

- [ ] **Step 1:** Requirements gain a line: git, plus what setup runs on the host: `openssl`, `setpriv` (util-linux) and `ss` (iproute2), present on Debian and Ubuntu.
- [ ] **Step 2:** Install gains `git clone https://github.com/jeffcj/meshstead && cd meshstead` before `sudo deploy/setup.sh`, and one sentence: without membership of the docker group, run the `docker compose` commands with `sudo`.
- [ ] **Step 3:** The setup-link reprint: after Install you are already in `deploy/`; say "from `deploy/`" and drop the `cd deploy &&`.
- [ ] **Step 4:** "Upgrading an existing install to this version" (:613-635): rewrite its lead and steps 1-2 so they no longer require the four old settings or host Podman. Today `compose.yaml` refuses without `MESHSTEAD_SANDBOX_TOKEN`, `MESHSTEAD_EGRESS_TOKEN` and `POSTGRES_PASSWORD`, and `sudo deploy/setup.sh` writes them: so coming from any older version, run setup first (it backs nothing up: run `deploy/backup.sh` before only if Compose already starts), then the older notes. A container-backend install keeps its own path ("The container backend (frozen)", and the KVM-host refusal at :471).
- [ ] **Step 5:** Container backend step 6: "Then set `MESHSTEAD_SANDBOX_DIR` in `deploy/.env` to that folder".
- [ ] **Step 6:** "What setup does" step 1 mentions the new KVM stop (Task 1) in one clause.
- [ ] **Step 7: Commit** `docs: README install prerequisites, clone line, sudo note, and two stale lines`

### Task 6: Close the rest, verify, push

- [ ] **Step 1:** Ledger: `Ruling: the remaining deferred minors (list by line) are closed without change — test hygiene, style or edge cases nobody has hit — cost if wrong: one of them turns up later as a small bug.`
- [ ] **Step 2:** On APPSVR2: MicroVm DeployScriptTests + HttpsComposeTests, Vue suite, and a `--no-build` real-engine setup run is not needed (fakes cover it).
- [ ] **Step 3:** Fresh-context review of the diff (one reviewer, most capable model). One fix pass.
- [ ] **Step 4:** Push to `design/simple-install`; update PR #237's body (a "Follow-ups" bullet). No merge.
