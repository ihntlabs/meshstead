# Dev Workspaces, Slice D0, the Pinned Seccomp Profile: Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: superpowers:subagent-driven-development (or superpowers:executing-plans). Steps use checkbox (`- [ ]`) syntax. The Wolverine idiom gate does not apply: the sandbox service (`src/Meshstead.Sandbox`) has no Wolverine or Marten, only a minimal API over Docker.DotNet.

**Goal:** Every container the sandbox starts runs under one seccomp profile that ships with Meshstead. That covers today's sealed workspace containers and the checkpoint helpers, and later E1's workspace containers and D1's dev containers. Code in a workspace can no longer create a user namespace or use the kernel keyring. Nobody installs anything on the host for this, and a later change to the profile replaces every container made under the old one. Nothing new becomes possible for an agent. The kernel surface a workspace can reach gets smaller.

**Evidence:**
- **Sources.** Reconciliation `docs/superpowers/specs/2026-11-17-dev-workspaces-reconciliation.md` ("recon"): C8.1 (recon 269-285), the D0 row (recon 345), the probe tables (recon 371-397), DP2 (recon 530-595), and its end-list (recon 836-847). Its review, finding I2 (review-1 109-127). Dev design component 5 (dev 224-249). Code read on `origin/dev` **eb3f5fa**.
- **Probes** were run on the test host on 2026-11-17, in the login user's own rootless Podman. They are in **Evidence** at the end, verbatim. They settle the file-path question and test the profile below against real installs.
- **Corrections to the reconciliation** are listed under "Where the reconciliation is wrong". The plan follows the code and the probes where they disagree.

**Architecture:**
- **The profile** is `src/Meshstead.Sandbox/Seccomp/seccomp.json`, embedded in the assembly. It is generated once by `make-profile.py` (same folder) from Podman's default profile at a pinned version, plus the additions below. Its bytes are pinned by a test.
- **Its file name is its hash:** `seccomp-<first 16 hex of SHA-256>.json`. A changed profile has a new name.
- **Delivery, no host step.** At start the service writes the profile into the **folder that holds Podman's socket**. It writes atomically (a temp file, then a rename) with mode 0600. Every create passes Podman `seccomp=<that folder as the host sees it>/<name>`.
  - Compose already mounts that folder read-write at `/run/podman` (compose.yaml:86-94), so the folder exists today.
  - Before each container or helper create, the service writes the file again if it is missing.
- **One option, two builders.** `SealFlags` owns the security options, and `HelperFlags` takes them from the seal it already holds. The seal (`SealFlags.Difference`) requires exactly one `seccomp=` entry and requires it to be exactly this profile's host path. A container made with no profile, or under any other profile, therefore differs and is replaced.

**The file-path question, answered.** Podman's compat API takes a profile only as a file path. The service runs in its own Docker container, so the path has to be the one the **Podman process** sees on the host. The path inside the service's container does not work.
- **What is shared.** The service sees Podman's socket folder at `/run/podman`. On the host it is `MESHSTEAD_PODMAN_DIR`, which is `/run/user/<sandbox uid>/podman` (README step 6, compose.yaml:91). Read from the running deployment: `Source /run/user/1002/podman → /run/podman, RW true, user 1002:1002`.
- **What the service writes and what it passes.** The service writes `/run/podman/seccomp-<hash>.json`, and passes `seccomp=/run/user/1002/podman/seccomp-<hash>.json`.
- **How the service knows the host path.** Compose passes it the same variable it mounts: `Sandbox__SharedDirectoryOnHost: "${MESHSTEAD_PODMAN_DIR:?…}"`. So the path is right by construction.
- **Probed from a Docker container shaped like the service:** the host path created (201). The inside path failed: `opening seccomp profile failed: open /run/podman/seccomp-….json: permission denied`. That host's `/run/podman` is root's Podman folder; on a host without one, the same call fails with "no such file".
- **The file is read only at create.** Removed after create, the container still started and restarted, under the profile.
- **Lifetime.** `/run/user/<uid>` is a tmpfs, emptied at reboot. The service is restarted after a reboot (README step 8) and writes the file again at its start.

**The profile (revision 3).** It is Podman's default (containers-common v0.66.0, the same bytes as the test host's `/usr/share/containers/seccomp.json`) with these changes:
1. **Refused, `EPERM`, whatever the capabilities** (19 names): `setns bpf userfaultfd keyctl add_key request_key perf_event_open mount umount umount2 fsopen fsconfig fsmount fspick open_tree move_mount mount_setattr pivot_root open_by_handle_at`.
2. **User namespaces.** `clone` and `unshare` are allowed when the flags argument has no `CLONE_NEWUSER` (`0x10000000`). With it, they answer `EPERM`. `unshare(CLONE_FS)`, threads, fork and subprocesses keep working.
3. **`clone3` answers `ENOSYS`.** glibc then falls back to `clone`, whose flags can be filtered. Probed: with `EPERM` instead, Python's `threading` fails ("can't start new thread"), because glibc only falls back on `ENOSYS`.
4. **`io_uring_*` stay unlisted**, so they get the default `ENOSYS`, exactly as today.
5. **Architectures:** amd64 (with x86 and x32) and arm64 (with arm) only. On s390x `clone`'s flags are argument 1, so an index-0 filter would be wrong there. Meshstead's images are built for amd64 and arm64 (sandbox-runtime.Dockerfile:1-2).

Changes from recon C8.1 revision 2: `CLONE_NEWUSER` now answers `EPERM`, not `ENOSYS`, so `unshare -U` says "Operation not permitted", not "Function not implemented". `open_by_handle_at` is added: Podman's default allows it to any container holding `CAP_DAC_READ_SEARCH`, which every checkpoint helper holds (`HelperFlags.cs:38`). The architecture list is cut to amd64 and arm64. All three were probed.

**Tech Stack:** .NET 10, Docker.DotNet.Enhanced over Podman's Docker-compatible API, rootless Podman 5.7.0 with runc 1.4.0 (probed; the README supports Podman 4.0 or later, which was not probed), xunit.v3 + Shouldly + Alba.

## Global Constraints

- **Branches.**
  - Each task gets a worktree from a freshly fetched `origin/dev`, created once its dependencies have merged. Branch `feat/d0-<n>`, PR to `dev`. Never stack, never push `dev`/`main`, never merge.
  - **Order:** 1 → {2, 3}. Tasks 2 and 3 are independent of each other.
  - D0 is ready to deploy only when all three have merged: Task 3's green run is the compatibility evidence review I2 asked for.
- **Tests first, with named mutation proofs.**
  - Watch each test fail for the stated reason.
  - Break each guarded line. Its named test must go red while its control stays green. Restore the line, and list each break in the PR.
  - **A test that cannot fail on the bug it is named for is a finding.**
  - This slice is a security boundary. Every row gets a full proof.
- **Commands** (foreground only). `R=/home/jeff/source/porchlight/.superpowers/remote-test.sh`.
  - Sandbox, one class: `$R <wt> tests/Meshstead.Sandbox.Tests --filter-class "*X*"`.
  - Sandbox, everything: `$R <wt> tests/Meshstead.Sandbox.Tests`. Run it before every commit.
  - The suite runs in the login user's rootless Podman on the test host. Task 3's tests also need the internet.
- **Names.** Neutral words only. No personal names in code, tests, file names or comments.
  - The setting pair is `SharedDirectory` and `SharedDirectoryOnHost`. A test's containers and folders start with its `mstest-` prefix.
  - Every sentence a person reads (startup messages, README) is plain and has no first person.
- **No new host step, no new `.env` key.** `MESHSTEAD_PODMAN_DIR` already exists and is required.
- **Review.** Every task gets an Opus review. Task 2 also gets a T3 deep review that re-runs every mutation, because it is a security boundary that writes a host file shared by concurrent creates.

**Shared files** (merge in task order):
- **`src/Meshstead.Sandbox/Meshstead.Sandbox.csproj`:** Task 1 adds the embedded resource.
- **`README.md`, "The sandbox":** Task 2 adds the profile paragraph. Task 3 adds the contributor note. The two touch different paragraphs.
- **`tests/Meshstead.Sandbox.Tests/SyscallProbe.cs`:** Task 2 creates it. Task 3 does not use it.

---

### Task 1 [Sonnet]: The pinned profile, embedded, with its content pinned by tests

Why Sonnet: mechanical. A generated file, one small class, and a content test whose every literal is given here.

**Files:**
- Create: `src/Meshstead.Sandbox/Seccomp/make-profile.py` (below, verbatim), `src/Meshstead.Sandbox/Seccomp/seccomp.json` (its output), `src/Meshstead.Sandbox/SeccompProfile.cs`.
- Modify: `src/Meshstead.Sandbox/Meshstead.Sandbox.csproj`: `<EmbeddedResource Include="Seccomp/seccomp.json" LogicalName="Meshstead.Sandbox.seccomp.json" />`.
- Test: `tests/Meshstead.Sandbox.Tests/SeccompProfileTests.cs`. It needs no Podman; it parses the embedded bytes with `System.Text.Json`.

**Interfaces:**
```csharp
/// <summary>
/// The seccomp profile every container the sandbox starts runs under: Podman's default (containers-common v0.66.0)
/// with user namespaces, the kernel keyring, bpf, userfaultfd, perf events, the mount calls, setns and
/// open_by_handle_at refused, made by Seccomp/make-profile.py. Its file name is its hash, so a changed profile has a new name.
/// </summary>
sealed class SeccompProfile
{
    public static SeccompProfile Embedded { get; }        // the resource "Meshstead.Sandbox.seccomp.json", loaded once
    public ReadOnlyMemory<byte> Bytes { get; }
    public string FileName { get; }                         // FileNameOf(Bytes.Span)
    /// <summary><c>seccomp-</c>, the first 16 lowercase hex digits of the bytes' SHA-256, <c>.json</c>.</summary>
    internal static string FileNameOf(ReadOnlySpan<byte> bytes);
}
```

**The generator** (commit verbatim as `Seccomp/make-profile.py`; it is run by hand only when the profile is changed):
```python
#!/usr/bin/env python3
"""Makes Meshstead's pinned seccomp profile from Podman's default profile.

  python3 -I make-profile.py <containers-common seccomp.json> > seccomp.json

Input: containers/container-libs, tag common/v0.66.0, common/pkg/seccomp/seccomp.json
(sha256 886ae167646b7e5db381ecf7c31e6de720a8e8da15cf3202fe1f67f424af2b75; the same bytes as
Ubuntu 26.04's /usr/share/containers/seccomp.json). Output is deterministic.
"""
import hashlib
import json
import sys

PINNED = "886ae167646b7e5db381ecf7c31e6de720a8e8da15cf3202fe1f67f424af2b75"
EPERM, ENOSYS = 1, 38
CLONE_NEWUSER = 0x10000000

# Answer "not permitted" (EPERM), whatever capabilities the container holds.
DENIED = sorted([
    "setns", "bpf", "userfaultfd", "keyctl", "add_key", "request_key", "perf_event_open",
    "mount", "umount", "umount2", "fsopen", "fsconfig", "fsmount", "fspick", "open_tree",
    "move_mount", "mount_setattr", "pivot_root", "open_by_handle_at",
])
# Allowed only when the flags argument (index 0 on amd64 and arm64) has no CLONE_NEWUSER; EPERM when it has.
FILTERED = ["clone", "unshare"]
# "Not implemented", so glibc falls back to clone, whose flags can be filtered.
NOT_IMPLEMENTED = ["clone3"]
# Never listed, so they get the default action (ENOSYS), as in Podman's default.
UNLISTED = ["io_uring_setup", "io_uring_enter", "io_uring_register"]
ARCHES = {"SCMP_ARCH_X86_64", "SCMP_ARCH_AARCH64"}

raw = open(sys.argv[1], "rb").read()
if hashlib.sha256(raw).hexdigest() != PINNED:
    sys.exit("not the pinned containers-common v0.66.0 profile")
profile = json.loads(raw)

profile["archMap"] = [a for a in profile["archMap"] if a["architecture"] in ARCHES]
removed = set(DENIED + FILTERED + NOT_IMPLEMENTED + UNLISTED)
rules = []
for rule in profile["syscalls"]:
    rule["names"] = [n for n in rule["names"] if n not in removed]
    if rule["names"]:
        rules.append(rule)
rules.append({"names": DENIED, "action": "SCMP_ACT_ERRNO", "errnoRet": EPERM, "args": [],
              "comment": "meshstead: refused whatever the capabilities"})
rules.append({"names": FILTERED, "action": "SCMP_ACT_ALLOW",
              "args": [{"index": 0, "value": CLONE_NEWUSER, "valueTwo": 0, "op": "SCMP_CMP_MASKED_EQ"}],
              "comment": "meshstead: allowed without CLONE_NEWUSER"})
rules.append({"names": FILTERED, "action": "SCMP_ACT_ERRNO", "errnoRet": EPERM,
              "args": [{"index": 0, "value": CLONE_NEWUSER, "valueTwo": CLONE_NEWUSER, "op": "SCMP_CMP_MASKED_EQ"}],
              "comment": "meshstead: no new user namespace"})
rules.append({"names": NOT_IMPLEMENTED, "action": "SCMP_ACT_ERRNO", "errnoRet": ENOSYS, "args": [],
              "comment": "meshstead: glibc falls back to clone"})
profile["syscalls"] = rules
sys.stdout.write(json.dumps(profile, indent=2) + "\n")
```
(`SCMP_CMP_MASKED_EQ` takes the mask in `value` and the expected result in `valueTwo`. Podman accepts the `comment` field: probed.)

- [ ] **Step 1: Failing tests** in `SeccompProfileTests`:
  - `the_embedded_profile_is_the_reviewed_one`: SHA-256 of `Embedded.Bytes` is `356fe4d001c8712c721a523465a56c0d0c158fa95599d2faa0f54fbc79a003f0`, and the length is 20,227 bytes. A change to the profile must change this literal, so every change is a visible review item.
  - `the_file_name_is_the_hash_of_the_bytes`: `Embedded.FileName == "seccomp-356fe4d001c8712c.json"`. `FileNameOf` of the bytes with one byte changed gives another name. Control: `FileNameOf` of a copy of the same bytes gives the same name.
  - `the_default_answer_is_not_implemented`: `defaultAction` is `SCMP_ACT_ERRNO` and `defaultErrnoRet` is 38.
  - `the_profile_covers_amd64_and_arm64_only`: `archMap` is exactly `SCMP_ARCH_X86_64` (sub-architectures `SCMP_ARCH_X86`, `SCMP_ARCH_X32`) and `SCMP_ARCH_AARCH64` (sub-architecture `SCMP_ARCH_ARM`).
  - `the_profile_refuses_exactly_these_calls`: one rule with action `SCMP_ACT_ERRNO` and `errnoRet` 1 has exactly the 19 names of list 1. None of those names appears in any other rule.
  - `clone_and_unshare_are_allowed_only_without_a_new_user_namespace`: each of `clone` and `unshare` appears in exactly two rules, and no other rule names them.
    - An `SCMP_ACT_ALLOW` rule with exactly one argument `{index 0, value 268435456, valueTwo 0, op SCMP_CMP_MASKED_EQ}`, and no `includes`/`excludes`.
    - An `SCMP_ACT_ERRNO` / 1 rule with `{index 0, value 268435456, valueTwo 268435456, op SCMP_CMP_MASKED_EQ}`.
  - `clone3_is_not_implemented_so_glibc_falls_back`: `clone3` appears in exactly one rule, `SCMP_ACT_ERRNO` with `errnoRet` 38.
  - `io_uring_calls_fall_to_not_implemented`: `io_uring_setup`, `io_uring_enter` and `io_uring_register` appear in no rule.
  - `everything_else_podman_allows_is_still_allowed`: the names in rules with action `SCMP_ACT_ALLOW`, no `args` and empty `includes`/`excludes`, sorted and joined with `\n`, are 354 names. Their SHA-256 is `1be34241c2a8487d0f0b56ab91bfa52f8bd72717e0096cd66f27cb43b8ebdc49`. Podman v0.66.0's unconditional allow rule had 370 names; the difference is exactly the 16 that lists 1-3 move out of it.
- [ ] **Step 2: Run** `*SeccompProfile*` → FAIL, because `SeccompProfile` does not exist.
- [ ] **Step 3: Implement.**
  - Fetch the input: `gh api -H "Accept: application/vnd.github.raw" "repos/containers/container-libs/contents/common/pkg/seccomp/seccomp.json?ref=common/v0.66.0" > /tmp/<own dir>/common.json`.
  - Then `python3 -I src/Meshstead.Sandbox/Seccomp/make-profile.py /tmp/<own dir>/common.json > src/Meshstead.Sandbox/Seccomp/seccomp.json`. `sha256sum` must print `356fe4d0…a003f0`.
  - Write `SeccompProfile`, and add the resource.
- [ ] **Step 4: Run** the same, then the full Sandbox suite → PASS. **Mutation proofs** (each on a scratch copy of `seccomp.json`, or in `SeccompProfile`):
  - remove `keyctl` from the deny rule → `…refuses_exactly_these_calls` red;
  - make the `CLONE_NEWUSER` deny rule `errnoRet` 38 → `clone_and_unshare_…` red;
  - drop the filtered `SCMP_ACT_ALLOW` rule and put `clone` back in the big allow rule → `clone_and_unshare_…` red;
  - list `io_uring_setup` under `EPERM` → `io_uring_calls_…` red;
  - set `clone3` to 1 → `clone3_…` red;
  - keep `SCMP_ARCH_S390X` → `…amd64_and_arm64_only` red;
  - drop `read` from the allow rule → `everything_else_…` red;
  - change one byte of the file → `…the_reviewed_one` red;
  - `FileName` is a constant `seccomp.json` → `the_file_name_is_the_hash…` red.

  The pin test also goes red for every file edit above; that is expected. The named test is the one that must go red.
- [ ] **Step 5: Commit** `feat(sandbox): the pinned seccomp profile, embedded, its content pinned by tests`

---

### Task 2 [Opus]: Every container and helper runs under the profile, and the seal checks its name

Why Opus: a security boundary. It writes a host file that parallel creates read, and it changes the seal every reuse goes through. Its one subtle failure mode is a wrong path, and that fails closed: every create fails, and no container runs without the profile.

**Files:**
- Create: `src/Meshstead.Sandbox/ProfileFile.cs`; `tests/Meshstead.Sandbox.Tests/SyscallProbe.cs`; `tests/Meshstead.Sandbox.Tests/Seal/ProfileTests.cs`.
- Modify, in `src/Meshstead.Sandbox/`:
  - `SandboxSettings.cs`: two settings.
  - `PodmanSandboxRunner.cs`: `StartAsync` `:87-109` writes the profile after the engine checks, before `:106`; adds a `ProfileNotWritable` message.
  - `SealFlags.cs`: the constructor, `For` `:65`, `Difference` `:101-103`, the class doc `:7-12`.
  - `HelperFlags.cs`: `:85` and the class doc.
  - `WorkspaceContainers.cs` `:293-294` and `Checkpoints.cs` `:362-366`: `Ensure()` before each create.
- Modify elsewhere: `deploy/compose.yaml` (sandbox `environment`, `:96-99`); `README.md`, "The sandbox".
- Test (modify): `Seal/SealTests.cs` (`the_container_is_created_with_the_seal_flags` and `Tampered` `:309`); `Seal/LifecycleTests.cs` (the theory at `:162-220`); `Seal/ComposeSealTests.cs`.

**Interfaces:**
- **`SandboxSettings`:**
  ```csharp
  /// <summary>The folder the service writes its seccomp profile into, as the service sees it. Empty: the folder of
  /// Endpoint's unix socket (in Docker Compose, /run/podman). Required when Endpoint is not a unix socket.</summary>
  public string SharedDirectory { get; set; } = "";
  /// <summary>The same folder as Podman sees it: the host path when the service runs in a container
  /// (Compose sets it from MESHSTEAD_PODMAN_DIR). Empty: SharedDirectory.</summary>
  public string SharedDirectoryOnHost { get; set; } = "";
  ```
- **`ProfileFile`:**
  ```csharp
  /// <summary>The profile as Podman reads it: written by this service into a folder it shares with Podman, named by its hash.</summary>
  sealed class ProfileFile(SeccompProfile profile, string directory, string directoryOnHost)
  {
      public string LocalPath { get; }        // Path.Join(directory, profile.FileName)
      public string HostPath { get; }         // Path.Join(directoryOnHost, profile.FileName)
      public string SecurityOption { get; }   // "seccomp=" + HostPath
      /// <summary>Writes the bytes to a temp file in the folder, mode 0600, then renames it over LocalPath. At start.</summary>
      public void Write();
      /// <summary>Write() only when LocalPath is missing. Before each create: the file is read only then.</summary>
      public void Ensure();
  }
  ```
  - The temp name is unique per call (`.<name>.<guid>.tmp`), so concurrent writers (many runners in one test process, or two creates at once) never leave a half-written file under the real name.
  - No test can catch a torn write reliably. The review checks for the temp file and the rename; an in-place `File.WriteAllBytes` is a finding.
- **`PodmanSandboxRunner.StartAsync`.** After the engine checks (so `the_service_stops_when_the_engine_cannot_be_reached` keeps its message):
  - Resolve the folder: `SharedDirectory`, else the folder of `new Uri(Endpoint).LocalPath` when the scheme is `unix`. Otherwise throw `"Sandbox:SharedDirectory is required when Sandbox:Endpoint is not a unix socket."`.
  - `Write()`. On any `IOException` or `UnauthorizedAccessException`, throw `InvalidOperationException(ProfileNotWritable(folder))`: "The sandbox can't write its seccomp profile into {folder}. Sandbox:SharedDirectory must be a folder the service can write; under Docker Compose it is the Podman socket's folder, mounted read-write at /run/podman."
  - Log `"Seccomp profile {FileName} written"` at information level.
  - Then `new SealFlags(_settings, info.CpuLimit, profile)`.
- **`SealFlags`:**
  - The constructor is `SealFlags(SandboxSettings settings, bool cpuLimit, ProfileFile profile)`.
  - `public ProfileFile Profile => profile;`
  - `public IList<string> SecurityOptions => ["no-new-privileges", profile.SecurityOption];`. `For` uses `SecurityOpt = [.. SecurityOptions]`.
  - **`Difference`:** right after the no-new-privileges check, `var seccomp = securityOpt.Where(o => o.StartsWith("seccomp", StringComparison.Ordinal)).ToList(); if (seccomp is not [var only] || only != profile.SecurityOption) return "seccomp profile";`. The existing `unconfined` check stays for the other options.
  - Podman reports the option exactly as it was passed (probed: `SecurityOpt=["no-new-privileges","seccomp=/run/user/1000/podman/seccomp-….json"]`). A container made by today's code reports `['no-new-privileges']`.
- **`HelperFlags.For`:** `SecurityOpt = [.. seal.SecurityOptions]`. The helper doc gains "under the same seccomp profile as the workspace containers".
- **Before each create:** `seal.Profile.Ensure()` at `WorkspaceContainers.cs:293` (under the key's lock, before the volume and the create), and at `Checkpoints.cs:362` (`helper.Seal.Profile.Ensure()`; `HelperFlags` exposes `Seal`).
- **Compose** (sandbox `environment`): `Sandbox__SharedDirectoryOnHost: "${MESHSTEAD_PODMAN_DIR:?set MESHSTEAD_PODMAN_DIR in .env}"`. No new mount, and no new `.env` key.
- **`SyscallProbe`** (test helper): `public const string Python`. It is the script from Evidence E3, printing one line per call (`<name> allowed (returned n)` or `<name> refused <ERRNO>`), each call in a fresh child process. It is run with `python3 -I -` and the script on stdin.
- **README**, "The sandbox", after the paragraph on workspaces (README 613-618):
  > Every workspace and helper container runs under Meshstead's own seccomp profile, which ships with the sandbox: no user namespaces, no kernel keyring, no `bpf`, `userfaultfd`, perf events or mount calls. The service writes it into the Podman socket's folder as `seccomp-<hash>.json` when it starts; there is nothing to install. Tools that sandbox themselves with user namespaces (a browser's own sandbox, `bwrap`, Podman inside a workspace) need their no-sandbox option.

- [ ] **Step 1: Failing tests.**
  - **`SealTests`:**
    - `the_container_is_created_with_the_seal_flags` asserts `host.SecurityOpt` is exactly `["no-new-privileges", "seccomp=" + <shared folder>/seccomp-356fe4d001c8712c.json]`.
    - New `Tampered` rows: `("no seccomp profile", SecurityOpt = ["no-new-privileges"])`, which is today's container; `("another seccomp profile", …"seccomp=<folder>/seccomp-0000000000000000.json")`; `("seccomp unconfined", …"seccomp=unconfined")`; `("two seccomp profiles", the current one and another)`.
  - **`LifecycleTests.a_container_whose_seal_was_changed_is_replaced_not_reused`** gains two rows, each made by hand, started, then used through the runner. It must be replaced, with `kept.txt` kept:
    - `"no seccomp profile"`: the upgrade case, a container made by today's code.
    - `"an older profile"`: the test writes the embedded bytes plus one trailing newline under their own hashed name in the shared folder, makes the container under it, and deletes that file at the end.
  - **`ProfileTests`** (real Podman, collection `podman`). Unless a test says otherwise, it starts its runner with `SharedDirectory` set to a fresh `mstest-` temp folder of its own:
    - `the_profile_is_written_at_start_under_its_hashed_name`: after `StartRunnerAsync`, `<folder>/seccomp-356fe4d001c8712c.json` holds exactly `SeccompProfile.Embedded.Bytes`, with mode 0600. No other file is left in the folder (no temp file).
    - `the_service_refuses_to_start_when_it_cannot_write_the_profile`: the folder is mode 0500, and `StartRunnerAsync` throws `InvalidOperationException` naming `Sandbox:SharedDirectory`. Control: the same folder at 0700 starts.
    - `podman_opens_the_profile_at_its_host_path`: `SharedDirectory = <tmp>/real` and `SharedDirectoryOnHost = <tmp>/link`, where `link` is a symlink to `real`.
      - The container's `SecurityOpt` names `<tmp>/link/…`, and a run refuses `unshare -U true` with "Operation not permitted".
      - Control: with `SharedDirectoryOnHost = <tmp>/absent`, the first run throws, and the exception carries the engine's "opening seccomp profile failed". No container is left. This is the shape of the service-in-a-container case: the folder the service writes is not the path Podman opens.
    - `a_missing_profile_file_is_written_again_before_the_next_container_or_helper`:
      - Run once, then delete the file. A run in the same container still works, because the file is read only at create (probed).
      - `StopAsync`, then run again: it works, and the file is back.
      - Delete it again and make a checkpoint (`RunAsync` with a checkpoint id): it is `Created`, and the file is back.
    - `a_run_cannot_create_a_user_namespace`, through the runner:
      - `unshare -U true` exits non-zero with "Operation not permitted".
      - The probe prints `unshare refused EPERM` and `clone(NEWUSER) refused EPERM`.
      - Control: the same probe in a container made by hand from `Seal.For(...)` with the seccomp entry removed prints `unshare allowed` and `clone(NEWUSER) allowed`.
    - `a_run_cannot_use_the_kernel_keyring`: `keyctl`, `add_key` and `request_key` are refused `EPERM`. Control (default profile): `keyctl allowed`.
    - `io_uring_is_not_implemented_and_threads_still_start`:
      - `io_uring_setup refused ENOSYS` and `clone3 refused ENOSYS`.
      - `unshare(CLONE_FS) works`, `thread works`, `fork works`, `subprocess exit 0`.
    - `the_other_refused_calls_answer_not_permitted`:
      - `setns`, `bpf`, `userfaultfd`, `perf_event_open`, `mount`, `fsopen`, `open_tree`, `pivot_root` and `open_by_handle_at` are each refused `EPERM`.
      - Control (default profile): `setns refused EBADF` and `open_tree allowed`. For the rest the kernel already refuses an unprivileged caller, so Task 1's content test is what pins them; the test says so in a comment.
    - `a_helper_runs_under_the_profile`:
      - `new HelperFlags(settings, runner.Seal).For(key, HelperAccess.Look, ["python3", "-I", "-c", <probe of unshare(NEWUSER) and open_by_handle_at>])` is created and started by hand, waited for, and its logs read.
      - Its `SecurityOpt` holds the profile, and the logs show both calls refused `EPERM`.
      - Control: the same parameters with the seccomp entry removed give `open_by_handle_at` `EINVAL` (it reached the kernel; probed). The four helper capabilities include `DAC_READ_SEARCH`, which unlocks that call in Podman's default.
  - **`ComposeSealTests.the_sandbox_is_told_its_podman_folder_on_the_host`:** the sandbox's `Sandbox__SharedDirectoryOnHost` is exactly the source string of its one mount (`${MESHSTEAD_PODMAN_DIR:?…}`).
- [ ] **Step 2: Run** `*Profile*`, `*SealTests*`, `*Lifecycle*`, `*ComposeSeal*` → FAIL: `SharedDirectory` and `ProfileFile` do not exist, and the containers carry no profile.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the same, then **the full Sandbox suite** → PASS. Every existing class must stay green under the profile. Most at risk:
  - `RunLimitTests` (fork bombs, the pids limit, the timeout's process-group kill: clone-heavy);
  - `CheckpointTests` (helpers as `0:0` with four capabilities: tar, chown, restore);
  - `StreamedRunTests`, `ExportTests` and `ZipTests` (bash and python scripts);
  - `FingerprintTests`, `LifecycleTests`, `StalledEngineTests`, `WorkspaceTests` and `WorkspaceLifecycleTests`.

  The planner ran this whole suite with the profile hard-wired into both builders (Evidence E7). One run had a single failure, `FingerprintTests.out_of_time_is_no_fingerprint`, a test that expects about 70 ms of hashing not to fit in 40 ms. It passed in every rerun.
  - If it fails for you, rerun that class alone. If it fails again, also run it on an unmodified `origin/dev` before blaming the profile.
  - Record the result in the PR.

  **Mutation proofs:**
  - drop the profile from `SealFlags.For` → `a_run_cannot_create_a_user_namespace` and `…keyring` red, and their controls still green;
  - drop it from `HelperFlags.For` → `a_helper_runs_under_the_profile` red;
  - delete the seccomp check in `Difference` → the `no seccomp profile` and `an older profile` rows red, in both `SealTests` and `LifecycleTests`;
  - check only `StartsWith("seccomp=")` → the `another seccomp profile` and `an older profile` rows red;
  - pass `LocalPath` instead of `HostPath` → `podman_opens_the_profile_at_its_host_path` red;
  - remove the `Ensure()` at `WorkspaceContainers.cs:293` → `…written_again_before_the_next_container…` red at its container step; remove the one in `Checkpoints` → red at its helper step;
  - drop the `Write()` at start → `the_profile_is_written_at_start…` red;
  - swallow the write's exception → `the_service_refuses_to_start…` red;
  - name the file `seccomp.json` → `…under_its_hashed_name` red;
  - remove the compose variable → `ComposeSealTests…podman_folder_on_the_host` red.
- [ ] **Step 5: Commit** `feat(sandbox): every workspace and helper container runs under the pinned seccomp profile; the seal checks its name`

**Upgrade, rollback and restarts** (what the tests above and the existing ones already cover; no extra code):
- **First start after the upgrade.** `IdleReaper.StartAsync` (`IdleReaper.cs:16`) reaps every container of the prefix before the service serves. That covers workspace and helper containers, running or not (`WorkspaceContainers.cs:190-199`). So no container made under the old code is ever reused.
  - The new runner writes the profile before the reap: hosted services start in order (`SandboxHost.cs:62-64`).
  - Each workspace's next command makes its container under the profile. Files in the volumes stay.
  - Cost to a running workspace: what any restart of the service costs today. A command running at the moment of the upgrade ends with the old process, and its container is removed at the new start. D0 adds nothing to that.
- **The seal check is the backstop**, not the upgrade path. It catches:
  - a container the start-up reap could not remove, which is logged and left (`WorkspaceContainers.cs:186-188`);
  - a container made by hand, or by another process on the same prefix.
  
  An idle one is replaced at its next use. A busy one gets no new command (existing rule, `WorkspaceContainers.cs:281-285`).
- **Rollback to the previous image.** The old service reaps every container, including those under the profile, and makes new ones without it, as today.
  - The profile file it leaves in the Podman folder is about 20 KB, harmless, and gone at the next reboot.
  - Going forward again writes the same name: same bytes, same hash.
- **A later profile change.** New bytes give a new name. The start reaps the old containers, and the seal rejects any that survive. The old file is left (see What to delete or simplify).
- **The service restarts mid-run** (a crash, or `docker compose restart`). The core's call fails, as today. Workspace containers and any helper left running are orphans until the next start reaps them; a helper's `.partial` file is cleared as today. The profile is written again at that start.
- **A reboot** empties `/run/user/<uid>`. The service is started again after the Podman socket (README step 8) and writes the file at its start.

---

### Task 3 [Sonnet]: Real installs and toolchains run under the profile, on real Podman

Why Sonnet: tests only. The containers, commands and expected lines are given here, and each was run once by the planner (Evidence E4-E6).

It is independent of Task 2. It writes `SeccompProfile.Embedded` into its own `mstest-` temp folder under `FileName` and creates its containers by hand with `seccomp=<that path>`. Nothing in the service changes.

**Files:**
- Create: `tests/Meshstead.Sandbox.Tests/Seal/ProfileWorkloadTests.cs`.
- Modify: `README.md`, "The sandbox", the contributor paragraph (README 651-654).

**Interfaces** (test-only):
- **`AgentShape(network: default)`**, as `10001:10001`:
  - read-only root, `CapDrop ALL`, `no-new-privileges` plus the profile, `--init`;
  - `/tmp` tmpfs 512 MiB, `HOME=/workspace`, working directory `/workspace`, its own `mstest-` volume at `/workspace`;
  - `NetworkMode ""` (the engine's default network), and no resource limits.

  It is the sealed shape with a network, because no install can run without one before E1. The test is about the profile, not the network.
- **`InstallShape`**, D1's install exec: `0:0`, `CapDrop ALL`, `CapAdd CHOWN DAC_OVERRIDE FOWNER FSETID SETUID SETGID`, a writable root, `no-new-privileges` plus the profile, and the default network.
- **`ExecAsync(id, user, script)`** returns the exit code, stdout and stderr. It uses Docker.DotNet's exec, as `PodmanSandboxRunner.MemoryKillsAsync` does.
- **Every test first runs `unshare -U true` in its container** and asserts "Operation not permitted". So no row can pass because the profile was not applied.

- [ ] **Step 1: Failing tests** (each row is one `[Fact]`; versions are pinned):
  - `npm_installs_and_node_runs_workers_and_children_under_the_profile` (AgentShape, runtime image):
    - `npm init -y >/dev/null && npm install --no-audit --no-fund express@4.21.2 esbuild@0.24.0` → exit 0;
    - `node -e 'require("express"); console.log("express loads")'` → `express loads`;
    - `npx esbuild --version` → `0.24.0`. That is a Go binary, so the Go runtime's own `clone` calls are covered.
    - `UV_USE_IO_URING=1 node -e '<a worker posting 6*7; fs.promises.readFile; child_process.execFileSync("sh",["-c","echo hi"])>'` → the lines `worker says 42`, `fs read true`, `child: hi`.
  - `pip_installs_into_a_venv_and_a_process_pool_runs_under_the_profile` (AgentShape):
    - `python3 -m venv /workspace/.venv && /workspace/.venv/bin/pip install -q requests==2.32.3 pyyaml==6.0.2` → exit 0;
    - importing both prints `requests 2.32.3 yaml 6.0.2 True` (PyYAML's C extension loaded);
    - `concurrent.futures.ProcessPoolExecutor(4)` summing `abs` over `range(-5, 5)` prints `pool 25`.
  - `git_commits_clones_and_packs_under_the_profile` (AgentShape, offline): `git init`, a commit, `git clone file:///workspace/r r2`, `git -C r2 gc` → exit 0, and `git -C r2 log --oneline | wc -l` prints `1`.
  - `root_apt_get_installs_packages_under_the_profile` (InstallShape):
    - first `command -v tree sqlite3 file` finds none of them, so the install is real (the jq lesson, see the corrections);
    - `apt-get update -qq && apt-get install -y -qq --no-install-recommends tree sqlite3 file` → exit 0, with output containing `Setting up tree` and `Processing triggers for libc-bin`;
    - then `tree --version`, `sqlite3 --version` and `file /bin/sh` each exit 0.
  - `dotnet_restores_and_builds_under_the_profile` (AgentShape, image `mcr.microsoft.com/dotnet/sdk:10.0@sha256:ddbaedfc8b774389d91a511af08b77296f2c7a8d15d86f6214d2a87166933625`, pulled once by the test if missing, 929 MB):
    - `DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 dotnet new console -o app && dotnet add app package Humanizer.Core --version 2.14.1 && dotnet build app -nologo -v q && dotnet run --project app --no-build` → exit 0, with `Hello, World!` in stdout.
    - This is how D0 covers "a `dotnet build`": the runtime image has no SDK, so the test runs the SDK image under the same profile and flags.
  - Each test removes its containers and volume. The SDK image stays in the store, as the runtime image does.
- [ ] **Step 2: Run** `*ProfileWorkload*` against a scratch `seccomp.json` with `clone3` set to `errnoRet` 1 → FAIL, at the thread rows (Evidence E5: "RuntimeError: can't start new thread"). That is the failure this class exists to catch: a profile too tight for real tools.
- [ ] **Step 3: Implement** the class against the real profile.
- [ ] **Step 4: Run** `*ProfileWorkload*`, then the full Sandbox suite → PASS. **Mutation proofs** (on a scratch copy of `seccomp.json`; the Task 1 pin test going red as well is expected):
  - `clone3` → `EPERM`: the npm, pip and dotnet rows red;
  - remove the filtered `clone`/`unshare` allow rule: every row red;
  - create the containers without the seccomp entry: each row's opening `unshare -U` assertion red.
- [ ] **Step 5:** README contributor note: "The profile workload tests need the internet (the npm registry, PyPI, Debian's mirror, NuGet) and pull the .NET SDK image once (about 930 MB)." **Commit** `test(sandbox): real installs and toolchains run under the pinned seccomp profile`

---

## Where the reconciliation is wrong (corrected here; edit it when D0 is accepted)

1. **"A root `apt-get install jq` … succeeds"** (recon 282-284, 581-585) installed nothing. `jq` is already in the runtime image (`sandbox-runtime.Dockerfile:17`); the probe prints `jq-1.7` with no install. Re-run here with `tree`, `sqlite3` and `file`, none of which is in the image: they installed under the profile, `libc-bin` trigger included (E4). Task 3 checks first that the packages are absent.
2. **"Existing sealed containers are replaced once when the seal changes; with the five-minute idle reap that is harmless"** (recon 280-281) is not how the upgrade goes. The service's start removes every container of its prefix before it serves (`IdleReaper.cs:16`, `WorkspaceContainers.cs:190-199`). So no old container is ever seen by the seal on an upgrade. The seal check is the backstop for a container that reap could not remove.
3. **The user-namespace refusal** answered `ENOSYS` in revision 2 (recon 560, 568: it fell to the default action), although C8.1 lists the denials as `EPERM`. Revision 3 answers `EPERM`, with a second rule (E2).
4. **The deny list missed `open_by_handle_at`.** Podman's default allows it to a container holding `CAP_DAC_READ_SEARCH`, which every checkpoint helper holds. Probed: `EINVAL` (it reached the kernel) under the default, `EPERM` under the profile (E6).
5. **The architecture list.** Podman's default includes s390x, where `clone`'s flags are argument 1. The recon's filter is on argument 0. The profile keeps amd64 and arm64 only.
6. **"E1's egress directory parent, or until then the mounted Podman directory"** (recon 277). The Podman socket's folder is already shared read-write, and it is where the profile stays; nothing moves at E1. **D0's "Needs"** (recon 345) is therefore nothing new: that folder exists today (compose.yaml:86-94; the deployment's inspect shows `RW true`).
7. **"The seal checks the exact name"** (recon 279). Podman reports the full host path, so the seal compares the whole `seccomp=<host path>` entry (E1).
8. **Dev 247** ("small probes for `io_uring_setup`, `bpf`, `userfaultfd` fail with EPERM"). `io_uring_setup` stays `ENOSYS` by decision. The recon's end-list names dev 228-244 but not 246-249; add them.
9. **"Still to run before D0 ships: the existing seal suite under the profile and a `dotnet build`"** (recon 284-285, 383): both have now run. The seal suite with the profile hard-wired is in E7. `dotnet new`, a NuGet restore, a build and a run in the SDK image under the profile are in E6.

## Deferred

- **The profile's name in `/status` and on Admin → Sandbox:** this belongs to C7's status work (with the engine, storage and dev self-check rows), planned with D1.
- **E1 and D1 containers:** each uses `SealFlags.SecurityOptions`, so it gets the profile with no further work. Their seals are their own slices.
- **Podman 4.x and crun:** not probed. The compat API's `seccomp=<path>` has been in Podman since 2.x, but a run on Podman 4.9.3 belongs with C6.1's engine runs.
- **A tighter allow list** (dropping unused calls from Podman's 354): no evidence that it is worth the compatibility risk. Revisit with gVisor (W4).

## Open questions for Jeff

None depart from the standing principles. The profile is a fixed floor that protects the host, and so everyone's data and secrets. That is the kind of floor the principles allow, and dev's anti-goal and C8.1 already decided it.

**Decided (default; Jeff can override):**
- **Where the profile lives:** the Podman socket's folder, permanently. It is set by two settings, `SharedDirectory` (defaulting to the socket's folder) and `SharedDirectoryOnHost` (which Compose sets from `MESHSTEAD_PODMAN_DIR`). E1 may put its socket folders under the same pair rather than adding another.
- **`CLONE_NEWUSER` answers `EPERM`** ("Operation not permitted"), not `ENOSYS`.
- **`open_by_handle_at` is refused** for every container.
- **amd64 and arm64 only.**
- **A 16-hex-digit hash prefix** in the file name.
- **No start-up container check.** Probed: Podman checks the image before it opens the profile, so a check would need the image, and the image may not be built yet. Instead:
  - the start fails if the folder cannot be written;
  - a missing file is written again before each create;
  - a wrong host path shows as the engine's "opening seccomp profile failed" on the first create, and Compose cannot get it wrong because the mount and the setting use one variable.
- **Old profile files are never deleted.** Two installs (two prefixes) may share one sandbox user's Podman; the folder is a tmpfs emptied at reboot; a file is about 20 KB.
- **Task 3 uses the internet** and a 929 MB SDK image on its first run, as listed in the README.
- **The generator is committed** beside the profile, so a regeneration is reproducible and its diff reviewable.
- **File mode 0600.** Podman runs as the same user.

## What to delete or simplify

- **The host step and installer step for a profile** (review I2): none. The service writes it.
- **A move of the profile to E1's folder:** none. It stays in the folder already shared.
- **A start-up self-check container:** not built (see Decided).
- **Clean-up of old profile files:** not built.
- **A separate profile for dev, helpers or E1:** one profile, one `SecurityOptions`, two builders.
- **Podman's MIPS and s390x entries** in the profile.
- **The idea that the seal replaces containers on upgrade:** the start-up reap already removes them. The seal check is only the backstop, and the plan says so rather than adding upgrade logic.
- Not deletable:
  - the per-create `Ensure()` (one stat; it turns a deleted file into nothing instead of an outage);
  - the pin test on the bytes (it makes every profile change a reviewed literal);
  - Task 3's dotnet row (the only evidence for a toolchain the runtime image lacks).

---

## Evidence (probes, 2026-11-17)

All commands ran over `ssh jeff@10.0.0.11`, as the login user, in that user's rootless Podman, except E1's service-shaped client: one throwaway Docker container from the local `node:24-alpine` image. The deployment was only read, with `docker inspect`. Throwaway names began `probe-d0-`. Every container, volume, image, profile file and probe folder was removed afterwards. No host configuration was changed, and nothing ran as the sandbox user. Output is verbatim except where cut with "…". `P` is `/run/user/1000/podman/seccomp-<hash>.json`, and `IMG` is `localhost/meshstead-sandbox-runtime:test`.

### E0. Host and input

```
$ podman --version; uname -m
podman version 5.7.0
x86_64
$ sha256sum /usr/share/containers/seccomp.json; dpkg -S /usr/share/containers/seccomp.json
886ae167646b7e5db381ecf7c31e6de720a8e8da15cf3202fe1f67f424af2b75  /usr/share/containers/seccomp.json
golang-github-containers-common: /usr/share/containers/seccomp.json      (0.66.0+ds2-3)
$ gh api … containers/container-libs … common/pkg/seccomp/seccomp.json?ref=common/v0.66.0 | sha256sum
886ae167646b7e5db381ecf7c31e6de720a8e8da15cf3202fe1f67f424af2b75
$ python3 -I make-profile.py common.json > seccomp.json; sha256sum seccomp.json; wc -c seccomp.json
356fe4d001c8712c721a523465a56c0d0c158fa95599d2faa0f54fbc79a003f0  seccomp.json
20227 seccomp.json
$ ls -ld /run/user/1000/podman
drwxr-xr-x  2 jeff jeff  60 Nov 11 18:51 /run/user/1000/podman
$ docker inspect porchlight-sandbox-1 --format "User={{.Config.User}} ReadonlyRootfs={{.HostConfig.ReadonlyRootfs}} Mounts={{json .Mounts}}"
User=1002:1002 ReadonlyRootfs=true Mounts=[{"Type":"bind","Source":"/run/user/1002/podman","Destination":"/run/podman","Mode":"","RW":true,"Propagation":"rprivate"}]
```

Podman v0.66.0's rules for the names that change: one unconditional allow rule of 370 names includes `clone clone3 unshare keyctl setns mount umount umount2 fsopen fsconfig fsmount fspick open_tree move_mount mount_setattr pivot_root`. `userfaultfd` is `EPERM`. `bpf` and `perf_event_open` are allowed only with `CAP_SYS_ADMIN`, `CAP_BPF` or `CAP_PERFMON`, and `open_by_handle_at` only with `CAP_DAC_READ_SEARCH`. `add_key`, `request_key` and `io_uring_*` are unlisted (default `ENOSYS`). For comparison, Docker's default (`moby/profiles` `seccomp/default.json`) refuses `unshare`, `setns`, `mount` and `fsopen` without `CAP_SYS_ADMIN`, masks `clone`'s namespace flags, answers `clone3` with `ENOSYS`, and leaves `keyctl` and `io_uring_*` to its `EPERM` default.

### E1. The file path: a Docker container shaped like the service, talking to Podman through the mounted socket

```
$ docker run --rm --name probe-d0-svc --user 1000:1000 --network none --read-only --cap-drop ALL \
    --security-opt no-new-privileges:true -v /run/user/1000/podman:/run/podman -v $HOME/probe-d0:/probe:ro \
    node:24-alpine node /probe/pathprobe.js /run/user/1000/podman $IMG
wrote /run/podman/seccomp-70211c6df4dd85be.json (in this container)
host path: create 201 {"Id":"34ab580dffacdaca9f40aa791ade6310e8408de0163f1fd6c128ff7c170b18e7","Warnings":[]}
path inside the service container: create 500 {"cause":"permission denied","message":"container create: opening seccomp profile failed: open /run/podman/seccomp-70211c6df4dd85be.json: permission denied","response":500}
inspect 200 SecurityOpt=["no-new-privileges","seccomp=/run/user/1000/podman/seccomp-70211c6df4dd85be.json"]
$ ls -l /run/user/1000/podman            # on the host
srw-rw---- 1 jeff jeff     0 Nov 11 18:51 podman.sock
-rw-r--r-- 1 jeff jeff 19871 Nov 17 01:42 seccomp-70211c6df4dd85be.json
```

(`pathprobe.js` writes the profile to `/run/podman/<name>.tmp`, renames it to `<name>`, and POSTs `/v1.41/containers/create` with `SecurityOpt ["no-new-privileges", "seccomp=<path>"]`, once with each path. The 70211c… profile was an earlier draft of revision 3; E2-E7 use the final one.)

```
== a container made with the sealed flags and no seccomp option (today's code), compat inspect
SecurityOpt= ['no-new-privileges']
== the profile file moved away after create
start 204
OSError: [Errno 38] Function not implemented          # unshare(CLONE_NEWUSER) under that draft: still under the profile
restart after stop 204
== a create naming the file while it is missing
{"cause":"no such file or directory","message":"container create: opening seccomp profile failed: open /run/user/1000/podman/seccomp-70211c6df4dd85be.json: no such file or directory","response":500}
== a create naming a missing image and a missing profile
{"cause":"image not known","message":"no such image: localhost/probe-d0-none:x: image not known","response":404}
```

### E2. The kernel surface: sealed flags as 10001, default profile against the final profile

Flags: `--rm --network none --read-only --cap-drop ALL --security-opt no-new-privileges --user 10001:10001 --init`. The probe (`SyscallProbe.Python`, Task 2) is `sysprobe.py`. It runs each call in a fresh child process, so a call that succeeds cannot change what later calls see. An earlier run without that isolation showed `clone(NEWUSER) refused EPERM` under the default profile, because the preceding `unshare(CLONE_NEWUSER)` had already moved the process into an unmapped namespace.

```
== sealed flags, Podman default profile
unshare            allowed (returned 0)
keyctl             allowed (returned 227798856)
add_key            refused ENOSYS
io_uring_setup     refused ENOSYS
bpf                refused EPERM
userfaultfd        refused EPERM
perf_event_open    refused EPERM
setns              refused EBADF
mount              refused EPERM
fsopen             refused EPERM
open_tree          allowed (returned 3)
pivot_root         refused EPERM
open_by_handle_at  refused EPERM
clone3             allowed (returned 22)
…
clone(NEWUSER)     allowed
unshare(CLONE_FS)  works
thread             works
fork               works, child exit 7
subprocess         exit 0
== sealed flags, final profile (seccomp-356fe4d001c8712c.json)
unshare            refused EPERM
keyctl             refused EPERM
add_key            refused EPERM
io_uring_setup     refused ENOSYS
bpf                refused EPERM
userfaultfd        refused EPERM
perf_event_open    refused EPERM
setns              refused EPERM
mount              refused EPERM
fsopen             refused EPERM
open_tree          refused EPERM
pivot_root         refused EPERM
open_by_handle_at  refused EPERM
clone3             refused ENOSYS
clone(NEWUSER)     refused EPERM
unshare(CLONE_FS)  works
thread             works
fork               works, child exit 7
subprocess         exit 0
unshare: unshare failed: Operation not permitted        # util-linux `unshare -U true`
```

Revision 2's single filtered allow rule (no `EPERM` rule) gave `unshare refused ENOSYS`, `clone(NEWUSER) refused ENOSYS` and `unshare: unshare failed: Function not implemented`.

### E3. The probe script (`SyscallProbe.Python`)

```python
# Calls each syscall with harmless arguments and prints how it ended. Run as python3 -I -
import ctypes, errno, os, platform, sys, threading, functools
print = functools.partial(print, flush=True)
libc = ctypes.CDLL(None, use_errno=True)
N = {"x86_64": dict(keyctl=250, add_key=248, request_key=249, bpf=321, userfaultfd=323, perf_event_open=298,
                    setns=308, mount=165, pivot_root=155, open_by_handle_at=304, unshare=272, clone=56),
     "aarch64": dict(keyctl=219, add_key=217, request_key=218, bpf=280, userfaultfd=282, perf_event_open=241,
                     setns=268, mount=40, pivot_root=41, open_by_handle_at=265, unshare=97, clone=220)}[platform.machine()]
N.update(io_uring_setup=425, open_tree=428, fsopen=430, clone3=435)
def call(name, *args):
    pid = os.fork()
    if pid:
        os.waitpid(pid, 0); return
    ctypes.set_errno(0)
    r = libc.syscall(N[name], *args)
    e = ctypes.get_errno()
    print(f"{name:18} " + (f"allowed (returned {r})" if r >= 0 else f"refused {errno.errorcode.get(e, e)}"))
    os._exit(0)
call("unshare", 0x10000000)                         # CLONE_NEWUSER
call("keyctl", 0, ctypes.c_long(-3), 0)             # KEYCTL_GET_KEYRING_ID, session keyring, no create
call("add_key", b"user", b"probe", b"x", 1, ctypes.c_long(-3))
call("io_uring_setup", 1, ctypes.create_string_buffer(120))
call("bpf", 0, ctypes.create_string_buffer(64), 64)
call("userfaultfd", 0)
call("perf_event_open", ctypes.create_string_buffer(128), 0, -1, -1, 0)
call("setns", -1, 0)
call("mount", b"none", b"/tmp", b"tmpfs", 0, None)
call("fsopen", b"tmpfs", 0)
call("open_tree", -100, b"/", 0)
call("pivot_root", b"/", b"/")
call("open_by_handle_at", -100, ctypes.create_string_buffer(136), 0)
call("clone3", ctypes.create_string_buffer(88), 88)
# clone(CLONE_NEWUSER|SIGCHLD) in a fresh process, so a success cannot leave this one in a new namespace
pid = os.fork()
if pid == 0:
    ctypes.set_errno(0); r = libc.syscall(N["clone"], 0x10000000 | 17, 0, 0, 0, 0)
    if r == 0: os._exit(0)
    print("clone(NEWUSER)     " + ("allowed" if r > 0 else "refused " + errno.errorcode.get(ctypes.get_errno(), "?")), flush=True)
    os._exit(0)
os.waitpid(pid, 0)
try:
    os.unshare(os.CLONE_FS); print("unshare(CLONE_FS)  works")
except OSError as e: print("unshare(CLONE_FS)  refused", errno.errorcode[e.errno])
t = threading.Thread(target=lambda: None); t.start(); t.join(); print("thread             works")
pid = os.fork()
if pid == 0: os._exit(7)
print("fork               works, child exit", os.waitstatus_to_exitcode(os.waitpid(pid, 0)[1]))
import subprocess; print("subprocess         exit", subprocess.run(["true"]).returncode)
```

Task 2 adds `request_key` (x86_64 249, aarch64 218) to the calls; the table already has its numbers. Task 1's content test, not this script, pins `umount2`, `fsconfig`, `fsmount`, `fspick`, `move_mount` and `mount_setattr`.

### E4. Real installs under the final profile (AgentShape and InstallShape of Task 3, ordinary network)

```
$ podman run --rm $IMG sh -c 'jq --version; command -v tree sqlite3 file || echo "tree, sqlite3, file: absent"'
jq-1.7
tree, sqlite3, file: absent
== npm, as 10001, sealed flags but an ordinary network
$ … sh -c 'npm init -y >/dev/null && npm install --no-audit --no-fund express@4.21.2 esbuild@0.24.0 2>&1 | tail -1; node -e "require(\"express\"); console.log(\"express loads\")"; npx esbuild --version'
npm warn install-scripts Run `npm install-scripts ls` to review, or `npm install-scripts approve <pkg>` to allow.
express loads
0.24.0
== node workers, child processes, libuv with io_uring asked for (UV_USE_IO_URING=1)
child: hi
fs read true
worker says 42
== pip in a venv, and a process pool
requests 2.32.3 yaml 6.0.2 True
pool 25
== git (local init, commit, clone, gc; and an https clone)
1
git gc rc=0
https clone rc=0
== root apt-get install of packages not in the image, the six capabilities, writable root
update rc=0
Setting up libmagic-mgc (1:5.46-5) ...
Setting up libmagic1t64:amd64 (1:5.46-5) ...
Setting up file (1:5.46-5) ...
Setting up tree (2.2.1-1) ...
Setting up sqlite3 (3.46.1-7+deb13u2) ...
Processing triggers for libc-bin (2.41-12+deb13u4) ...
install rc=0
tree v2.2.1 (c) 1996 - 2024 by Steve Baker, Thomas Moore, Francesc Rocher, Florian Sesser, Kyosuke Tokoro
3.46.1
/bin/sh: symbolic link to dash
```

The image's npm (from `node:24-trixie-slim`) no longer runs install scripts unless they are approved (the `install-scripts` warning). So `esbuild`'s binary came from its platform package, not from a postinstall script. That is npm's own default and independent of the profile.

### E5. The mutation Task 3 exists to catch: `clone3` answering `EPERM`

```
== mutant: clone3 answers EPERM instead of ENOSYS
Traceback (most recent call last):
  …
RuntimeError: can't start new thread
python thread rc=1
```

### E6. The helper shape, and the .NET SDK under the final profile

```
== checkpoint-helper shape: 0:0, CHOWN DAC_OVERRIDE DAC_READ_SEARCH FOWNER, read-only root
tar create rc=0
./ ./d/ ./d/f ./l
pinned profile, open_by_handle_at: -1 1
control, Podman default profile, open_by_handle_at: -1 22
== mcr.microsoft.com/dotnet/sdk:10.0, as 10001, read-only root, every capability dropped, HOME=/workspace, ordinary network
digest=sha256:ddbaedfc8b774389d91a511af08b77296f2c7a8d15d86f6214d2a87166933625 size=929146660
An issue was encountered verifying workloads. For more information, run "dotnet workload update".
new rc=0
add package + restore rc=0
    0 Warning(s)
    0 Error(s)
build rc=0
Hello, World!
== control, Podman default profile
An issue was encountered verifying workloads. For more information, run "dotnet workload update".
control, Podman default profile: new rc=0
```

(The workload warning appears under the default profile too, so it is not the profile's.)

### E7. The existing Sandbox suite with the profile hard-wired into both builders

A scratch copy of `origin/dev` eb3f5fa, with one line changed in each of `SealFlags.cs:65` and `HelperFlags.cs:85`: `SecurityOpt = ["no-new-privileges", "seccomp=/run/user/1000/podman/seccomp-356fe4d001c8712c.json"]`. Run with `remote-test.sh <copy> tests/Meshstead.Sandbox.Tests`. Podman refuses a create whose profile file is missing (E1), so every container in these runs was made under the profile:

```
== run 1
failed Meshstead.Sandbox.Tests.Seal.FingerprintTests.out_of_time_is_no_fingerprint (2s 214ms)
  Shouldly.ShouldAssertException : await hurried.FingerprintAsync(_key, CancellationToken.None)
      should be null but was
  "fcafe6918df94d960e9593d896a086be1a769f5aca7fe36e9af0d38d8e4bc1b2"
  total: 401
  failed: 1
  succeeded: 400
== FingerprintTests alone, three times, same copy
  total: 16   failed: 0        (each of the three runs)
== run 2, the whole suite again
  total: 401
  failed: 0
  succeeded: 401
  skipped: 0
… Meshstead.Sandbox.Tests.dll (net10.0|x64) passed (11m 26s 938ms)
```
