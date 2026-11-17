# Review 1 of the D0 plan (the pinned seccomp profile)

Plan: `docs/superpowers/plans/2026-11-17-d0-seccomp-profile.md` at f3eef23 (from `origin/dev` eb3f5fa).
Cites: `plan:N` is the plan, `recon:N` the reconciliation, `dev:N` the dev design, all as they are in this worktree.

## Verdict

**Sound with changes.** No critical finding. The file-path answer, the profile and the upgrade story hold against
the code and against probes re-run here. Six changes are worth making before the tasks are handed out: three are
about tests, one about diagnosis, one about where Task 3 runs, one about staleness against `origin/dev`.

## What was checked, and how

- **Read:** the plan; recon C8, the D0 row, DP2 and the end-list; review-1 I2; dev component 5; `SealFlags.cs`,
  `HelperFlags.cs`, `PodmanSandboxRunner.cs`, `WorkspaceContainers.cs`, `Checkpoints.cs`, `IdleReaper.cs`,
  `SandboxHost.cs`, `SandboxSettings.cs`, `SandboxApi.cs`; `PodmanFixture.cs`, `SealTests.cs`, `LifecycleTests.cs`,
  `ComposeSealTests.cs`; `deploy/compose.yaml`, both sandbox Dockerfiles, `.env.example`; README "The sandbox".
- **Reproduced the profile.** Fetched containers-common `common/v0.66.0` `seccomp.json` (sha256 `886ae167…2b75`,
  as plan:101), ran the plan's generator verbatim: output sha256 `356fe4d0…a003f0`, 20,227 bytes, as plan:154. The
  unconditional allow rule has 354 names with sha256 `1be34241…dc49`, and the 16 names that left it are exactly
  those of plan:164. Upstream's `archMap` does include `SCMP_ARCH_S390X` (plan:378).
- **Probed on a second engine** (this laptop: rootless Podman **4.9.3 with crun 1.14.1**, the pair plan:388 defers),
  with the generated profile, sealed flags, throwaway `probe-fable-d0-*` containers, all removed afterwards:
  - compat create with `seccomp=<path>`: 201. Compat inspect: `['no-new-privileges', 'seccomp=<the path as passed>']`.
  - The plan's probe script (plan:535-584) through `podman exec`: every line identical to plan:509-527
    (`unshare refused EPERM` … `clone3 refused ENOSYS`, `clone(NEWUSER) refused EPERM`, threads, fork and subprocess work).
  - File moved away after create: restart works and `unshare -U true` is still refused. A create naming the missing
    file: 500, `opening seccomp profile failed: … no such file or directory`.
  - Two extra probes, used in I4 and I6 below.
- **Not verified:** nothing was run on the test host or the deployment. E1-E7 of the plan are taken as written,
  except where reproduced above. Not checked: the owner and mode of `/run/user/1002/podman` on the deployment (the
  plan only reads `docker inspect`); Debian 12's Podman 4.3.1; a host with SELinux; that `clone3` answering `EPERM`
  breaks threads (plan E5; consistent with the known glibc 2.34 behaviour, not re-run); Docker's current default
  profile (I6 cites it from memory).

## Answers to the seven questions, in brief

1. **File path.** Holds.
   - The mount is read-write: `compose.yaml:90-94` has no `read_only`, and the service runs as the socket's owner
     (`compose.yaml:79`). The setting and the mount would use the same `${MESHSTEAD_PODMAN_DIR:?…}` (`compose.yaml:91`,
     plan:240). Inspect reports the entry exactly as passed, on 5.7.0/runc (plan:461) and on 4.9.3/crun (above).
   - Who can write beside the socket: only the sandbox user (folder 0755, plan:445). That user already holds the
     Podman socket, so a replaced file gives it nothing it lacks. No workspace or helper container mounts the folder
     (`SealFlags.cs:67-70`, `HelperFlags.cs:42-59`). A swap between the seal check and the create is therefore not a
     new exposure. 0600 and the rename are fine; the content is public, so the mode is tidiness.
   - A reboot, or the user's runtime folder going away, also kills the socket, so the service is already down; its
     next start writes the file (`SandboxHost.cs:62-64`: the runner starts before the reaper). No new failure mode.
   - Other environments: the test harness and a `dotnet run` on the host use the socket's own folder for both
     paths, which is right. The weak spot is a wrong `SharedDirectoryOnHost` outside Compose: see I2.
2. **Profile content.** Everything dev:228-229 lists is refused. Nothing a real tool needs is newly broken beyond
   what the plan says (tools that make user namespaces). One surface the design did not list stays open: I6.
3. **Upgrade and rollback.** Confirmed. `IdleReaper.StartAsync` (`IdleReaper.cs:14-18`) removes every container
   of the prefix, running or not, before the host listens (`WorkspaceContainers.cs:190-199`, list with `All = true`
   at `:349`). Files live in volumes and stay; nothing is checkpointed first and nothing needs to be. A command in
   flight ends with the old process, as on any restart today. The old image ignores the unknown setting and the
   leftover file, and its seal (`SealFlags.cs:101-103`) accepts a `seccomp=<path>` entry, so a rollback does not fail.
4. **Tests.** Most can fail on their bug. Exceptions and gaps: I4. Task 3's place in the suite: I3. The byte pin
   is worth keeping as the single catch-all (it is the only test that catches a changed capability rule such as
   `kcmp` or `chroot`); the second hash and the repeated file-name literal are change-detectors: I5.
5. **The nine corrections.** All nine confirmed; table at the end.
6. **Sizing and order.** Three tasks in the order 1 → {2, 3} is right. Opus for Task 2 is right. Missing and
   deletable items: I2, I3, M1-M7.
7. **Idiom gate.** Confirmed. `Meshstead.Sandbox.csproj` references only `Docker.DotNet.Enhanced` and the protocol
   project; no task touches Wolverine or Marten code.

## Critical

None.

## Important

### I1. The plan is one merge behind `origin/dev`: scratch workspaces landed in the files it edits

- **Where.** `git diff eb3f5fa origin/dev --stat -- src/Meshstead.Sandbox tests/Meshstead.Sandbox.Tests`:
  `WorkspaceContainers.cs` +104, `SandboxApi.cs` +53, `PodmanSandboxRunner.cs` +1, new `ScratchTests.cs` (432 lines).
- **Problem.**
  - Line cites into `WorkspaceContainers.cs` are stale. On `origin/dev` the create is at `:395-396` (plan:197, 239,
    296 say `:293-294`), the busy rule at `:383-386` (plan:312 says `:281-285`), `ReapOrphansAsync` at `:196-207`
    (plan:304, 375 say `:190-199`), "logged and left" at `:192-193` (plan:309 says `:186-188`).
  - `ReapOrphansAsync` now also removes scratch volumes at start (`origin/dev` `:206`). The upgrade paragraph
    (plan:304-307) says "Files in the volumes stay"; for scratch workspaces they do not, by design.
  - E7's 401 tests (plan:660-680) do not include `ScratchTests` or `ScratchApiTests`, and neither is in the
    "most at risk" list (plan:281-284). They go through the same `EnsureLockedAsync`, so the risk is low.
  - The recon also moved on `origin/dev` (+7 lines after 149, +13 after 289), so the plan's recon cites shift.
- **Replacement.** Re-cite against current `origin/dev`. Add `ScratchTests` and `ScratchApiTests` to plan:281-284.
  In plan:306 write "Files in the volumes stay, except a scratch workspace's, which the start removes as today."

### I2. A wrong host path fails closed but nobody can see why

- **Where.** plan:188 ("its one subtle failure mode is a wrong path"), plan:401-404.
- **Problem.** plan:404 says a wrong host path "shows as the engine's 'opening seccomp profile failed' on the first
  create". It does not show anywhere. A failed run is logged as the exception's type only
  (`SandboxApi.cs:113`: `"Run in {Workspace} failed: {ExceptionType}"`), and the core gets the fixed text
  `CouldNotRun`. Checkpoint failures are logged the same way (`Checkpoints.cs:151`, `:231`, `:296`).
  - **Scenario.** A non-Compose install runs the service in a container and forgets `SharedDirectoryOnHost`, or a
    `compose.override.yaml` changes the mount but not the variable, or `MESHSTEAD_PODMAN_DIR` is a relative path
    (Compose resolves the mount against the project folder; the setting gets the raw text). The service starts
    clean, logs "Seccomp profile … written", and every command in every workspace then fails with
    `DockerApiException` in the log and nothing else.
  - The start-up check was dropped (plan:401) for a good reason, so the first create is the only place left to say it.
- **Replacement.** Add to Task 2:
  - At both create sites, catch the engine's refusal whose body contains `seccomp profile` and rethrow
    `InvalidOperationException(ProfileNotReadable(hostPath))`, logged once at error level with its text:
    "Podman can't open the seccomp profile at {HostPath}. Sandbox:SharedDirectoryOnHost must be the folder
    Sandbox:SharedDirectory as Podman sees it; under Docker Compose both come from MESHSTEAD_PODMAN_DIR."
  - At start, refuse a `SharedDirectoryOnHost` that is not a rooted path.
  - The start-up log line names both paths: `"Seccomp profile written to {LocalPath}; Podman is given {HostPath}"`.
  - Test: the `absent` control of `podman_opens_the_profile_at_its_host_path` (plan:257) asserts that message and
    that it was logged. Mutation: remove the catch → red.

### I3. Task 3 puts the internet and a 929 MB pull into the suite every later task must run before every commit

- **Where.** plan:52-53 ("Sandbox, everything … Run it before every commit"), plan:358, plan:406.
- **Problem.**
  - There is no CI in the repository (no `.github`). The suite runs through `remote-test.sh`, which gives the
    whole run `timeout 1500`. The suite already takes 11 m 27 s (plan:680), before `ScratchTests` and before
    Task 2's real-Podman class. A first run that pulls 929 MB and then does five installs can run out of that
    time and look like a failure.
  - Offline, or with one registry slow, five tests go red for a reason unrelated to the change under test. The
    plan gives no way to leave them out and does not say what they do offline.
  - These tests are evidence about the profile's bytes. They say something new only when `seccomp.json` or the
    runtime image changes.
- **Replacement.** Each test in `ProfileWorkloadTests` starts with
  `Assert.SkipUnless(Environment.GetEnvironmentVariable("MESHSTEAD_TEST_NETWORK") == "1", "needs the internet; set MESHSTEAD_TEST_NETWORK=1")`
  (the same shape as `MESHSTEAD_TEST_PODMAN`, `PodmanFixture.cs:122`). A skip is counted and visible. In Global
  Constraints: "Run `MESHSTEAD_TEST_NETWORK=1 … --filter-class "*ProfileWorkload*"` in the PR of Task 3, in any PR
  that changes `seccomp.json` or `sandbox-runtime.Dockerfile`, and before a deploy; paste the summary." Put the
  same sentence in the failure message of `the_embedded_profile_is_the_reviewed_one` and in the README note.

### I4. Tests that cannot fail on what they are named for, and three properties with no test

- **`the_other_refused_calls_answer_not_permitted`** (plan:270-272). For `bpf`, `userfaultfd`, `perf_event_open`,
  `mount`, `fsopen`, `pivot_root` and (as 10001) `open_by_handle_at`, the default profile already answers `EPERM`
  (plan:492-500). Seven of its nine assertions pass with no profile at all. The plan says so, but the name does not.
  The property the profile adds, "whatever the capabilities" (plan:29), has no runtime test.
  - **Replacement.** Keep `setns` and `open_tree` in a test named `setns_and_open_tree_are_refused`. Add
    `mount_is_refused_even_with_sys_admin`: a container made by hand as `0:0` with `CapAdd ["SYS_ADMIN"]` and the
    profile refuses `mount("none", "/tmp", "tmpfs")` with `EPERM`; the control, the same container without the
    seccomp entry, mounts it. Probed here on Podman 4.9.3: default `mount allowed`, pinned `mount refused EPERM`.
    Mutation: take `mount` out of the deny rule → red.
- **The whole entry is compared** (plan:236, correction 7) but no row would catch a compare of the file name only.
  - **Replacement.** A `Tampered` row and a `LifecycleTests` row `"the same file name in another folder"`:
    `seccomp=<another folder>/<Embedded.FileName>`. Mutation: compare `Path.GetFileName` → red.
- **`Sandbox:SharedDirectory is required when Sandbox:Endpoint is not a unix socket`** (plan:228) has no test.
  - **Replacement.** `the_service_refuses_to_start_without_a_folder_when_the_endpoint_is_not_a_socket`, with a
    fake `IEngineInfo` and `Endpoint = "tcp://127.0.0.1:1"`. Mutation: fall back to the current directory → red.
- **Two mutations are missing from the lists** although their assertions exist: `defaultAction` set to
  `SCMP_ACT_ALLOW` (plan:156; the most important line in the file), and the file written with mode 0644 (plan:253).

### I5. One pin, not three

- **Where.** plan:154 (bytes), plan:164 (a second SHA-256, of 354 names), and the literal
  `seccomp-356fe4d001c8712c.json` in plan:155, 247, 253.
- **Problem.** A profile change must then update a hash, a second hash and a file name in three tests. The second
  hash says only "something in the allow list changed", not which name, so it will be updated without being read.
- **Replacement.**
  - Keep `the_embedded_profile_is_the_reviewed_one` as the only literal pin.
  - Commit the generator's input beside it as `Seccomp/podman-default.json` (17,525 bytes). Replace
    `everything_else_podman_allows_is_still_allowed` with: every upstream rule, minus the 22 moved names and the
    dropped architectures, is in the profile unchanged, and the profile has exactly four more rules. A failure
    then names the rule. It also covers the capability rules, which today only the byte pin covers.
  - Task 2's tests use `SeccompProfile.Embedded.FileName`, never the literal.

### I6. A sealed, network-none container can still open a hypervisor socket

- **Where.** plan:29-33 and plan:450. Not in dev:228-229's list, so not a miss against the design.
- **Found.** Probed here, sealed flags, pinned profile, as 10001: `socket(AF_VSOCK)` is made (a connect to the
  host's CID timed out on this WSL2 machine); `AF_ALG` and `AF_NETLINK` sockets are made; `AF_PACKET` is refused.
  `AF_VSOCK` is not scoped by the network namespace, so "no network" does not cover it on a host that is itself a
  virtual machine. Docker's default profile refuses it (from memory of its v25 change; not re-read here).
- **Why not in D0.** Podman's `socket` rules already carry argument filters (`seccomp.json`, the five `socket`
  rules); adding a family filter means rewriting them and probing again. The hashed name makes a later revision cheap.
- **Replacement.** Add to Deferred: "**`socket(AF_VSOCK)`** (and `AF_ALG`): still allowed, as in Podman's default.
  Probe on the test host whether a sealed container can reach anything over it; refuse the family in the next
  profile revision." Do not let README's "no network" sentence stand for it meanwhile without that probe.

## Minor

- **M1. Evidence to add, and a Deferred item to shrink.** Podman 4.9.3 with crun 1.14.1 now has a run (above):
  same inspect text, same probe output, same errors. plan:37 and plan:388 can say so; only Debian 12's 4.3.1 is left.
- **M2. README wording** (plan:243). Podman has no "no-sandbox option". Replacement: "Tools that sandbox
  themselves with user namespaces (a browser's own sandbox, `bwrap`) need their no-sandbox option; rootless Podman
  or Docker inside a workspace does not work." The agent-facing hint belongs to D1's image notes (dev:240-241):
  name it in Deferred.
- **M3. Embedded resource in a Web SDK project** (plan:73). `Microsoft.NET.Sdk.Web` already takes `**/*.json` as
  content, so the profile would also be copied into the publish folder. Add `<Content Remove="Seccomp/seccomp.json" />`
  (and the same for `podman-default.json` if I5 is taken).
- **M4. `Ensure()` at each call site** (plan:239). Two sites today, more with E1 and D1, each to be remembered.
  Simpler: the builders ask the profile for the entry through one method that writes the file when it is missing
  (`profile.SecurityOptionForCreate()`), and `Difference` compares against the plain property. `HelperFlags` then
  need not expose `Seal`.
- **M5. Dead rules.** The generated profile keeps three rules for architectures it no longer lists
  (`includes.arches` ppc64le, s390/s390x, riscv64). Drop them in the generator, or say they are kept to stay close
  to upstream.
- **M6. The seal check for E1 and D1** (plan:387). They get the option from `SecurityOptions`, but each seal's
  own `Difference` must also make the check. Put the three lines of plan:236 in one method on `ProfileFile`
  (`IsTheOnlyProfileIn(securityOpt)`) and say in Deferred that E1 and D1 call it.
- **M7. Smaller points.**
  - The "older profile" file of `LifecycleTests` (plan:251) is written into the real socket folder. The seal
    compares text, so any `mstest-` temp folder does.
  - `ComposeSealTests` (plan:277) should also assert that the mount is not `read_only`; the reader's `Mount`
    record has no such field yet (`ComposeSealTests.cs:322`).
  - Attribution: the profile derives from containers-common (Apache-2.0). Add one line to the generator's
    docstring: "Derived from containers/container-libs, Apache-2.0; changes are listed above."
  - "E1 may put its socket folders under the same pair" (plan:396) decides something for E1 in D0. Delete the
    sentence; folders that workspace containers mount should not be decided here.
  - Task 3's npm row never runs an install script (plan:624). Add `npm rebuild esbuild` with scripts allowed, so a
    `postinstall` runs under the profile once.
  - Correction 3 (plan:376) says C8.1 "lists the denials as `EPERM`". C8.1 lists `EPERM` for the other calls
    (recon:273-275) and is silent on the user-namespace case. The change to `EPERM` is right; the sentence should
    say "revision 3 chooses `EPERM`", not that the recon contradicted itself.

## The nine corrections (question 5)

Lines are this worktree's. On current `origin/dev` add 7 to recon lines after 149 and 13 after 289.

| # | Plan's claim | Confirmed by | Spec lines to amend |
|---|---|---|---|
| 1 | The `jq` install installed nothing | `sandbox-runtime.Dockerfile:17` has `jq`; recon:585 prints `jq-1.7` | recon:282-284, the DP2 row recon:374, evidence recon:581-585 |
| 2 | The start removes old containers; the seal is the backstop | `IdleReaper.cs:14-18`, `WorkspaceContainers.cs:190-199` | recon:280-281 |
| 3 | User namespaces answer `EPERM` in revision 3 | recon:560, 568, 570 show revision 2's `ENOSYS`; generator output checked here | recon:270-275 (see M7 on the wording) |
| 4 | `open_by_handle_at` was missing | upstream allows it with `CAP_DAC_READ_SEARCH` (checked in the fetched file); `HelperFlags.cs:38` | recon:273-275 |
| 5 | s390x must go | upstream `archMap` lists `SCMP_ARCH_S390X` (checked); flags are argument 1 there | recon:270-275 (add the architectures) |
| 6 | The profile stays in the Podman socket's folder; "Needs" is nothing new | `compose.yaml:86-94` | recon:276-278, the D0 row recon:345 |
| 7 | The seal compares the whole entry | plan:461; inspect on 4.9.3 here | recon:279-280 |
| 8 | `io_uring_setup` stays `ENOSYS`; the end-list misses dev 246-249 | dev:247; recon:843 names 228-244 only | dev:247, recon:843 |
| 9 | The two remaining runs are done | plan E6 and E7 only (not re-run here; E7 predates `ScratchTests`) | recon:284-285, 345, 361, 383 |

## Questions for Jeff

- **Task 1 and Task 3 are given to Sonnet "because mechanical"** (plan:69, 324). The standing rule sends mechanical
  work to Pi unless the plan says why not. Task 1 (a generated file, one small class, literals given) fits Pi.
  Task 3 needs real Podman and the internet on the test host, which may be the reason not to. The plan should
  state the reason either way.

Nothing else departs from the standing principles. I6 is not a question: the floor already covers it, and it is
recorded as a follow-on.
