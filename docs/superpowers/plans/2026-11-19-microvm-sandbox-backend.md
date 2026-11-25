# MicroVM Sandbox Backend Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Revision 2:** the Fable review (`.superpowers/sdd/kata-spike/plan-review-1.md`, findings 1-34) and the owner's and coordinator's rulings on it. Findings are cited as (F n).

**Revision 3:** D3 decided as option B by the owner (2026-11-19), after T1 row 10 failed. VMs are child processes of the sandbox service inside its own container; no systemd anywhere in the VM path.

**Revision 4:** the Fable review of revision 3. No CH API socket (frozen copies through the guest agent, under the key lock, serve undo and backups); the engine socket hidden from the service under microVM; a per-boot secret between the service and the guest agent; PID 1 and the tokens; discard under Docker's seccomp becomes D5, measured in T6a before T10; the direct-child launcher moves to T2.

**Revision 5:** the T2 deep review. The boot secret travels on the VM's own read-only disk, not in a first-come `Hello`; a takeover quarantines the key. The agent build and catatonit move to a VM-only image, so the runtime image stays as T1 left it. More guest-side hardening (T2), and launcher, probe, forwarder and room-probe items for T6, T8, T9, T11 and T12.

**Goal:** wherever KVM is usable, each workspace machine (`p-`, `r-`, `s-`) is a microVM with its own kernel: cloud-hypervisor started by the sandbox service as its child, as the unprivileged sandbox account, inside the service's hardened container; a read-only block root, a per-key block workspace and layer, our own guest agent over vsock, egress over hybrid vsock. Where KVM is not usable the container backend runs as today, behind the same seam, and the doctor says isolation is weaker.

**Architecture:** the sandbox service keeps its HTTP API, auth, keys, per-key locks, admission, idle policy, checkpoint semantics and egress relay, made backend-neutral over one seam (`IMachineBackend`). The container code moves, unchanged in behaviour, into `Meshstead.Sandbox.Containers`; the new backend lives in `Meshstead.Sandbox.MicroVm`; the in-guest binary is `Meshstead.GuestAgent`. The service stays in Docker Compose, with its full hardening, and starts each VM's cloud-hypervisor as a direct child process inside its own container (`/dev/kvm` and the `kvm` group passed in; D3): no daemon, no systemd, no host mount is added.

**Tech Stack:** .NET 10 (host and NativeAOT guest agent), cloud-hypervisor v54 static, the cloud-hypervisor project's pinned guest kernel (`ch-release-v6.16.9-20261001`), ext4 images (e2fsprogs, debugfs), xUnit v3 + Shouldly + ArchUnitNET.

**Spec:** the owner's decisions of 2026-11-19 (design (b), microVM the default where KVM works, containers the fallback; D3 = option B), memory `project-microvm-isolation-tier.md`, `.superpowers/sdd/kata-spike/report.md` and `blockdev-benchmark.md` (every number below comes from them, except the option-B numbers, which come from T1's PR body), the agent-machine reviews `review-task4b.md`, `review-task6-root.md`, `review-task6a.md`, `review-task6.md`, and `plan-review-1.md`. Code read on `origin/dev` ec81395.

## Decisions for the owner

Settled (owner and coordinator, 2026-11-19):
- **D1 Containers under microVM: always on, the checkbox ticked and disabled, for persons and rooms.** The VM backend has no `containers` flag at all (no field, no `Difference`, no command-line switch, no layer replaced on a flip). For rooms this means every room VM has today's *ticked-room* floor (NNP off, file-capability `newuidmap`, user namespaces on, no seccomp); member-to-member integrity rests on the guest kernel, file capabilities with no setuid program reachable (F10), a forwarder no member can kill (F11) and host execs from the read-only lower (F18). The one alternative the owner could prefer: keep the flag for rooms only, where a flip costs a reboot, never a layer.
- **D2 No root in a room's VM.** Confirmed; reversed by the owner on 2026-11-25 (`2026-11-25-room-root-on.md`).
- **D3 DECIDED: option B (ruled by the owner, 2026-11-19).** T1 row 10 failed: from the service's container the account's user manager is reachable only with `apparmor=unconfined` and `pid: host` (Docker's AppArmor denies the session bus; the container's PID namespace breaks the manager's private socket). Under B the sandbox service, still a compose service with `cap_drop: ALL`, `no-new-privileges`, a read-only root and Docker's seccomp and AppArmor, starts each cloud-hypervisor as its own child inside its container, with `devices: /dev/kvm` and `group_add` of the host's `kvm` gid (read at install). No `/run/user` mount, no D-Bus, no linger, no `systemd-run`, no `pid: host`, no AppArmor change. T1 measured it (T1, the option-B check). What follows from it:
  - **Resource caps are shared, not per VM.** A VM's memory is bounded by its own guest RAM plus the VMM's overhead, its CPU by its vCPU count; the container's `mem_limit` and `cpus` bound all VMs together. The container's `/sys/fs/cgroup` is read-only, so there is no per-VM `MemoryMax`, `CPUQuota` or `TasksMax`; `nice` works. Admission's sum against `TotalMemoryMb` is what keeps VMs inside the container's cap.
  - **VMs die with the service.** Stopping, restarting or crashing the sandbox service kills every VMM; disks are clean after a journal replay at the next boot. Task 2's start pass already stops every machine, so only the cleanness of the stop changes.
  - **Setup is simpler.** `setup.sh` reads the `kvm` gid into `.env`; the account does not join `kvm`, and no user session is restarted (O2 closes). The jobs that need the container engine (stopping workspace containers, checking that every container workspace moved) move to `setup.sh`, on the host.
  - **The privilege story is simpler.** The only new grants are `/dev/kvm` and the `kvm` group, inside the existing container. No `pid: host`, no unconfined profile, no host mount beyond the existing egress folder (and a read-only bind of `vm/shared/` inside it); under microVM the engine socket is hidden from the service. The price: a VMM escape lands inside the service's container, so the walls there are landlock, CH's seccomp, read-only mounts, the hidden engine socket and a per-boot secret, not file modes (§3).

Open, for the owner:
- **D4 Migration is a one-way door (F25).** Recommended: once `setup.sh` has moved the workspaces into microVMs (the marker `vm/migrated`), a failing doctor under `auto` makes the sandbox refuse to run with the failing check's sentence; it never falls back to containers, whose volumes hold migration-day files. Alternative: a reverse-migration task (images back into volumes), about one task.
- **D5 Discard in the service's container.** Under Docker's default seccomp `io_uring` is refused; cloud-hypervisor's fallback disk backend logs `sparse=on requested but backend does not support sparse operations` and drops guest discards, so `fstrim` at sleep returns nothing and images only grow. The 71.8 MB figure, O1's undo-cost math and `VmFreeFloorGb` assumed `io_uring`. Options:
  1. **Accept growth.** An agent can permanently take `WorkspaceDiskGb` + `LayerDiskGb` (96 GB) per key by writing and deleting; undo points and backup copies sit at the high-water size; deleted files persist in undo points and in 14 nights of backups.
  2. **A trim-capable backend.** Docker's default seccomp allows `fallocate(PUNCH_HOLE)`, so the limit is cloud-hypervisor's fallback backend, not the container; another CH backend, or a newer CH version, may support sparse operations without `io_uring`. Unknown until T6a.
  3. **Host-side `fallocate --dig-holes` on sleeping images** (it scans for zero blocks and never parses the filesystem). UNVERIFIED, and likely to reclaim almost nothing: ext4 does not zero blocks on delete, and the fallback backend drops the discards that would.
  4. **Allow `io_uring_*`** with a custom seccomp JSON in place of Docker's default for the service. It contradicts D3's "Docker's default seccomp" and weakens the filter CH's own sits on: an owner ruling, not a measurement.
  Recommended: measure first (T6a: the backend options, and whether punch-hole works under the fallback); then prefer option 1 with a per-key disk limit (smaller `WorkspaceDiskGb` and `LayerDiskGb`, or a per-key floor), plus option 2 if a trim-capable backend exists; no custom seccomp unless the measurement shows no alternative. Decided before T10 starts.
- **O1 Undo and backup disk on ext4 (F28, F29).** Undo points are full sparse copies (free with btrfs or xfs reflinks); 10 of a busy 2 GB workspace can take about 20 GB. Recommended: accept it behind the existing `KeepCheckpoints`, with the doctor saying `Undo copies are full copies on this filesystem (ext4); xfs or btrfs make them free.`, and gate T14 on T13's measurement of a real `node_modules` workspace (10 undo points, 14 nights of backups) shown to you. If the number is too high, the next step is zstd for every undo point but the newest. These numbers assume guest discards punch holes; in the service's container they do not (D5), so O1 waits on D5's choice.
- **O2 The live sandbox account joins `kvm`: closed by D3 (B).** The account does not join `kvm`. The service container gets the group by `group_add` and the device by `devices`, both in `compose.microvm.yaml`, which `setup.sh` enables at the first microVM deploy (after T8); T1-T7 use only the test account. No `usermod`, no user-session restart. Undo: drop the override from `COMPOSE_FILE` and recreate the service.
- **O3 The test account `meshstead-vmtest` on the test host** (a new ssh-reachable account). Recommended: yes, before T1, with a logged undo and checksums of `/etc/passwd`, `group`, `shadow`, `gshadow`, `subuid`, `subgid` before and after:
  ```bash
  sudo useradd --create-home --shell /bin/bash meshstead-vmtest
  sudo usermod -aG kvm meshstead-vmtest
  sudo usermod --add-subuids 400000-465535 --add-subgids 400000-465535 meshstead-vmtest   # a free range: check /etc/subuid first
  sudo loginctl enable-linger meshstead-vmtest
  sudo install -d -m 700 -o meshstead-vmtest -g meshstead-vmtest ~meshstead-vmtest/.ssh
  echo 'restrict <the one public key>' | sudo install -m 600 -o meshstead-vmtest -g meshstead-vmtest /dev/stdin ~meshstead-vmtest/.ssh/authorized_keys
  sudo -u meshstead-vmtest bash -c 'curl -fsSL https://dot.net/v1/dotnet-install.sh | bash -s -- --channel 10.0'
  # undo: sudo loginctl disable-linger meshstead-vmtest; sudo pkill -u meshstead-vmtest; sudo userdel -r meshstead-vmtest;
  #       remove its lines from /etc/subuid and /etc/subgid if userdel left them; compare the checksums.
  ```
  `restrict` turns off forwarding and ptys for that one key. `.superpowers/remote-test-vm.sh` is `remote-test.sh` with that ssh user. The owner's own groups do not change. T1 row 10 also needs one `docker run` by the account that deploys today. Done before T1. Linger serves only T1's `systemd-run` harness, which T2 replaces with the direct-child launcher: from T2 the VM suites start each VMM as a child of the test process, so `loginctl disable-linger meshstead-vmtest` may follow once T2 has merged.

Everything else in this plan is decided.

## Review Focus (for the second review)

1. **The seam's call-recording proof (T3, T4a-c).** A recording proxy of `IDockerClient` logs every client call, reads included, with its key arguments; T4a and T4b must leave those goldens byte-identical with zero test edits; T4c may change tests only by the committed sed script. Is the recording complete enough to see a reordered inspect or stats call?
2. **Restore, frozen copies and migration ordering (T10, T13).** A frozen copy runs under the key lock and always thaws; a command arriving meanwhile waits and never heals a layer. There is never a moment without a `workspace.img` (copy to `.partial`, fsync, link, rename, fsync both folders); a fresh image is made only for a key with no workspace state at all; migration runs with the service stopped and verifies before it renames; the marker rule (D4).
3. **The room integrity of the guest (T12).** No setuid program but sudo; sudo not executable in rooms; file-capability `newuidmap` with NNP off; a forwarder as uid 10002; host execs and sysctls from the read-only lower; the chroot/NSS probe.
4. **The VMM as a child of the hardened service container (T1's option-B check, T6, T8).** The service in its Docker container (its uid, `cap_drop: ALL`, `no-new-privileges`, read-only root, Docker's seccomp and AppArmor), with only `/dev/kvm` and the `kvm` group added, spawns, stops, kills and reaps each VMM. The VMM gets an empty environment and cannot read the service (non-dumpable; PID 1, §3); the engine socket is hidden under microVM; the guest agent obeys only the holder of its boot's secret; the root image, kernel and binaries sit on a read-only mount, since landlock gives every disk `rw`; the service follows no symlink in `sock/`; per-VM bounds are its guest RAM and vCPUs, the container's caps bound the sum, and admission keeps the sum below the cap.
5. **Workspace lifetime is not machine lifetime (T6 row 3):** only `DeleteWorkspace` removes `disks/workspace.img` or `host/checkpoints/`; the start pass sweeps machine state only.
6. **A slow boot, a version mismatch or a corrupt workspace never deletes a layer** (T6 row 6, T8 row 1, T10 row 6).
7. **Nothing a guest writes is parsed, mounted or logged by the host** (Global Constraints; T2 row 5; T6 row 8).
8. What can still be deleted: push on the frame types, the `Hello` fields, the doctor checks.

## Global Constraints

- Self-hosting gets no harder. No host account or group changes: `deploy/vm/setup.sh` (one command, sudo) reads the `kvm` group's id into `.env` and enables the override that gives the service `/dev/kvm` and that group (D3), or the doctor explains it. No new OS account on the product host, no daemon, no root helper, no required install or upgrade step: the existing "rebuild the runtime image" step becomes `deploy/build-runtime.sh`, which also builds the VM-only guest image and the root image when the VM folder exists. A container-only install gets no new mount, variable or step and runs exactly as today: the runtime image, its Dockerfile and the README's build command stay as T1 left them; the guest agent's AOT build and catatonit live only in the VM-only image (§2).
- New settings (defaults): `Sandbox:Backend` = `auto` (`auto|microvm|containers`; compose `MESHSTEAD_SANDBOX_BACKEND`), `Sandbox:VmDirectory` = `<EgressDirectory>/vm` (host side `<EgressDirectoryOnHost>/vm`), `Sandbox:WorkspaceDiskGb` = 64, `Sandbox:LayerDiskGb` = 32, `Sandbox:KvmGid` (from `MESHSTEAD_KVM_GID`, set by the override only), `Sandbox:BackupCopyHour` = 3 (UTC; the daily frozen copy, §5). Constants: `VmOverheadMb` = 256, `GuestReserveMb` = 128 (RAM outside `work`), `VmFreeFloorGb` = 5, agent port 600, egress port 3128, guest CID 3, forwarder uid 10002. Every existing setting keeps its name and meaning for both backends.
- The override decides the backend under `auto`. Without `compose.microvm.yaml` the service has no `/dev/kvm`, so `auto` picks containers. With it (which `setup.sh` enables only together with the marker), the service has no engine socket, so `auto` picks microVM when every doctor check passes and otherwise stops with the failing check's sentence; it never picks containers over migrated workspaces (D4). This holds from T8 on, so between T13 and T14 too. T14 makes `setup.sh` the default install step on x86_64 KVM hosts; `setup.sh` refuses on arm64 until an arm64 host has passed the VM suite. `SandboxProtocol.Current` becomes 4 in T8 (`SandboxStatus.Isolation`, `SandboxStatus.Machines`); a protocol-3 core ignores both.
- Pinned downloads in `deploy/vm/versions.env` (`CH_VERSION`, `CH_SHA256_X86_64`, `CH_SHA256_AARCH64`, `KERNEL_VERSION`, `KERNEL_SHA256_X86_64`, `KERNEL_SHA256_AARCH64`); a mismatch stops the script; `--from <dir>` takes pre-downloaded files. The guest kernel is part of room integrity: the README says it is updated by a `versions.env` bump. **A cloud-hypervisor bump checks:** the landlock rules it adds for disks and sockets (§3), the fallback disk backend and discard (D5), and `--guest-reset-action=exit-vmm` once CH has it (then the launcher's interim kill at the rebooting event, T2, goes).
- **The host never mounts, fscks or parses an image a guest has written** (`workspace.img`, `layer.img`, undo copies and backups are bytes to it). Host-made images not yet booted may be read (`debugfs` in T1 and T13). Tests may run `e2fsck` on test images.
- No workspace key or request text enters a folder name, an argv or a kernel command line: folders are named by `id16` = the first 16 hex of SHA-256(prefix + key); the key is stored in `host/key` and compared on every open.
- Every exec head the service or the guest issues is absolute (`/bin/sh`, `/usr/bin/setpriv`, `/usr/bin/setsid`, `/usr/bin/timeout`); the guest's own execs come from the read-only lower (`/run/meshstead/ro/…`). Nothing the service runs resolves through `PATH` (review-task6-root.md, finding 1).
- Product text (README, prompts, UI, comments) is generic.
- Every task: one PR to `dev` from a fresh worktree off a freshly fetched `origin/dev`; tests first; each named mutation applied, seen red, reverted, listed in the PR body with before/after test counts; container suites via `.superpowers/remote-test.sh`, VM suites via `.superpowers/remote-test-vm.sh` with `MESHSTEAD_REQUIRE_KVM=1` (a skip is a failure there); the hidden-Unicode scan and `git merge-tree --write-tree origin/dev HEAD` before the PR; an Opus review of every task, deep where marked; one stream at a time, in order. Tests use the product path (`EnsureAsync` through the host), never a hand-built machine; a row whose precondition is absent cannot pass, so it proves its precondition first or is a recorded skip.

---

## 1. Architecture: the seam

`ISandboxRunner` already knows nothing about files: `SandboxApi` turns every file, zip, export, usage and fingerprint operation into an argv (`SandboxApi.cs:208-424`). A backend needs only exec, plus `Exists` for usage.

**Neutral today, tangled in container classes:**
- `PodmanSandboxRunner`: the budget/deadline/backstop clocks of `RunToEndAsync`, the `Wrapper` and `GroupKiller` text, the two-phase exec flow (create under the budget → `NotStarted`; start under the deadline → `Unanswered` and `RemoveIfAlone`; pump, feed, abandon, group kill, timeout, `Lost`/`OutOfMemory`; any create failure on a kept key → one heal, `:416-470`), `UsageAsync`, `DeleteWorkspaceAsync`, `FingerprintAsync`, the `StatusAsync` assembly → `SandboxRunner`.
- `WorkspaceContainers`: the `Workspace` entry, `UseAsync`/`EnsureAsync` (still returning the string id)/`ExclusiveAsync`/`PreemptAsync`/`EnterAsync`, the `EnsureLockedAsync` decision tree, the wake/replace/heal decisions, `ReapIdleAsync`, `ReconcileAdmissionAsync`, the start-pass decisions, `SetContainers`/`FlagFor` (the flag read from the existing machine before the want is formed, `:720-724`), `Persists`, `DiskWarning`, `Gone`, the holds → `WorkspaceMachines`.
- `Checkpoints` orchestration and texts → `Checkpoints` over `IWorkspaceStore`. `EgressSockets`, `CoreLink`, `ProxyRequest`, `AttemptCap`, `EgressSettings`: neutral, with the folder and modes from `IEgressPlacement`. From `SealFlags`: the key's kind, `User` 10001, `WorkspacePath`, the profile's variables, `AgentDirsCommand`, `HasNetworkSocket` → `MachineProfile`. Unchanged: `SandboxApi`, `TokenAuth`, `SandboxHost`, `MachineAdmission`, `IdleReaper`, `RunSpec`, `IRunnerDelays`, `OutputText`, the argv builders, and `Meshstead.SandboxProtocol` (the core-to-sandbox wire, distinct from this seam).

**Container-specific** (→ `Meshstead.Sandbox.Containers`, frozen: fixes only): `PodmanEngineInfo`/`IEngineInfo` and the startup checks (→ `ContainersDoctor`), the Docker client, `SealFlags` flags/labels/`Difference`/`ImageIdDifference`/`SystemPathsAreRoots`, `ProfileFile`, `SeccompProfile` and `Seccomp/*.json`, `HelperFlags` and the helper tar scripts, volumes, `LayerBytes`, `top`-based `IdleProcesses`, stats pids, the `GrantAgentDirs` exec, image warnings and label gates, the `MultiplexedStream` adapter, the container egress placement (`HostFolder`, 0755 key folder, 0666 socket).

**The seam** (`Meshstead.Sandbox.Abstractions`; the exec types exist from T1, the rest from T4a):

```csharp
public enum MachineKind { Person, Room, Scratch }
public enum MachineState { Created, Running, Stopped }
public enum ExecUser { Agent, Root }
public sealed record MachineWant(string Key, MachineKind Kind, bool Containers, bool Kept);
public sealed record MachineLook(string Id, string? Key, MachineState State, bool? Containers, long ReservedBytes); // Key null: an unlabelled leftover
public interface IDecision { }  // one per command or pass: the image asked at most once; a pass that cannot read it removes nothing, a command throws
public interface IMachineBackend
{
    string Name { get; }  string MemoryEventsPath { get; }  long ReserveBytes { get; }
    IWorkspaceStore Workspaces { get; }  IEgressPlacement Egress { get; }
    Task<DoctorReport> CheckAsync(CancellationToken ct);
    Task<BackendStatus> StatusAsync(CancellationToken ct);
    IDecision Begin(bool pass);
    Task<IReadOnlyList<MachineLook>> ListAsync(CancellationToken ct);       // the idle pass and the start pass
    Task<MachineLook?> LookAsync(string key, CancellationToken ct);
    Task<string?> DifferenceAsync(MachineLook m, MachineWant want, IDecision d, CancellationToken ct);
    // Create: the image, then the workspace, then beforeMachine() (the host's egress socket), then the machine: today's order (:843-851).
    // Create and Start throw only once the machine is confirmed not running (else the host's release leaves it running and unreserved).
    Task<string> CreateAsync(MachineWant want, IDecision d, Func<Task> beforeMachine, CancellationToken ct);
    Task StartAsync(string id, MachineWant want, IDecision d, CancellationToken ct);  // MachineCannotStartException
    Task<bool> StopConfirmedAsync(string id, string key);   // its own RemoveTimeout bound
    Task<bool> RemoveAsync(string id, string key);          // the machine and its layer; never the workspace
    Task SweepLeftoversAsync(CancellationToken ct);         // start pass: helpers, unlabelled leftovers, stale machine state
    Task<IPendingExec> PrepareExecAsync(string id, ExecUser user, IReadOnlyList<string> argv, CancellationToken budget); // any failure: MachineExecRefusedException
    Task<bool> IsGoneAsync(string id, CancellationToken ct);
    Task<bool> OnlyInfrastructureAsync(string id, CancellationToken ct);
    Task<bool> OutOfProcessIdsAsync(string id, long over, CancellationToken ct);
    Task<IReadOnlyDictionary<string, long>> DiskBytesAsync(IReadOnlyCollection<string> keys);
}
public interface IPendingExec : IAsyncDisposable { Task<IExecSession> StartAsync(CancellationToken deadline); }
public interface IExecSession : IAsyncDisposable
{
    ValueTask<ExecRead> ReadAsync(Memory<byte> into, CancellationToken ct);   // (Stdout|Stderr|End, count)
    ValueTask WriteStdinAsync(ReadOnlyMemory<byte> data, CancellationToken ct);
    ValueTask CloseStdinAsync(CancellationToken ct);
    Task<int?> ExitCodeAsync(CancellationToken ct);   // null: lost
}
// IWorkspaceStore: ExistsAsync, EnsureAsync, DeleteAsync, KeysAsync, SnapshotAsync(key,id,replace,keep,maxAge,limit) → SnapshotResult,
//   RestoreAsync(key,id) → RestoreResult {Restored, NotThere, Failed, HalfRestored}, HasAsync, DeleteCheckpointsAsync, SweepScratchAsync.
// IEgressPlacement: FolderPath(key) (a folder of sockets only, which the placement owns), SocketName, FolderMode, SocketMode.
```

The environment of an exec is the backend's (the container seal fixes it at create; the VM backend sends it per exec), filled from `MachineProfile`.

**How the refactor is proven (F1, F2, F6, F8).** T3, on unmodified `dev`: (a) client-call goldens: `IDockerClient` (a DI singleton, `SandboxHost.cs:60`) is replaced in the fixture by a recording `DispatchProxy` over each of its sub-clients, logging method and key arguments in call order, reads included, names normalised; (b) the container half of the contract suite at the API level. T4a and T4b: goldens byte-identical, the contract green, **zero test edits**. T4c: the renames, by a committed `tests/rename-map.sed`; applying it to `origin/dev`'s tests gives HEAD's tests byte for byte, except a named list of fixture files. Passed/skipped counts are equal at every step. T5 is pure moves (`git diff -M90%`).

## 2. Project layout

| Project | Kind | References | Holds |
|---|---|---|---|
| `Meshstead.Sandbox` | Web SDK exe | Abstractions, Containers, MicroVm, SandboxProtocol | API, auth, `SandboxRunner`, `WorkspaceMachines`, `Checkpoints`, admission, idle reaper, egress relay, doctor aggregation, backend selection (`BackendRegistration.cs`, the one file that names both backends) |
| `Meshstead.Sandbox.Abstractions` | class library (from T1) | SandboxProtocol | the seam, `SandboxSettings`, `MachineProfile`, `IRunnerDelays`, `DoctorReport` |
| `Meshstead.Sandbox.Containers` | class library | Abstractions, SandboxProtocol, Docker.DotNet.Enhanced | the Podman backend; the seccomp resources keep their logical names |
| `Meshstead.Sandbox.MicroVm` | class library | Abstractions, SandboxProtocol, GuestProtocol | the VMM child processes (`VmmProcess`; T1 shipped `VmmUnit.cs` for the gate, and T2 replaces it with direct-child spawning), machine folders and disks, the vsock client, the root image, the VM store, the VM doctor |
| `Meshstead.GuestProtocol` | class library, AOT-compatible | — | frames, ports, limits, version |
| `Meshstead.GuestAgent` | NativeAOT exe (linux-x64, linux-arm64) | GuestProtocol | the in-guest agent |
| `tests/Meshstead.Sandbox.Tests` | tests | host, Abstractions | API rows (`FakeRunner`), `MachineDecisionTests` on a recording fake, `BackendLayoutTests`, `Egress/` |
| `tests/Meshstead.Sandbox.Containers.Tests` | tests | host, Containers | `Seal/`, the goldens, `PodmanFixture`, `SyscallProbe`, the Podman-backed top-level suites |
| `tests/Meshstead.Sandbox.MicroVm.Tests` | tests | host, MicroVm, GuestAgent | VM rows (skip cleanly without KVM), codec and argv rows (run everywhere) |

The contract rows live in `tests/Shared/SandboxContract/`, compiled into both backend test projects. Namespaces follow assembly names. `BackendLayoutTests` pins (F7): types in `Meshstead.Sandbox` depend on neither `Docker.DotNet` nor `Meshstead.Sandbox.Containers` nor `Meshstead.Sandbox.MicroVm`, except `BackendRegistration`; MicroVm references neither Docker.DotNet nor Containers; Containers does not reference MicroVm; Abstractions references neither; GuestAgent only GuestProtocol. `Meshstead.slnx` gains the five projects; `Directory.Packages.props` gains nothing. `deploy/sandbox.Dockerfile` copies and restores every referenced project (T5) and installs `e2fsprogs` with `--no-install-recommends` (T6: the service makes workspace disks with `CreateSparseExt4`). It installs no systemd: cloud-hypervisor is a static binary the service runs from `vm/shared/bin/`, a read-only mount in its container (§3).

**Guest agent: C# NativeAOT.** The guest root is the runtime image (Debian 13, glibc), so no static linking is needed; it shares the codec with the host; the repo stays one language; it builds in a **VM-only image**, `deploy/vm/guest-root.Dockerfile`: `FROM` the runtime image, plus a pinned AOT stage (`mcr.microsoft.com/dotnet/sdk:10.0-noble-aot@<digest>`, publishing with `-p:NuGetAudit=false` inside that image only) and catatonit, built from the repo root. It is built only where the VM tooling runs (`KvmFixture`, `build-root.sh`, and T8's `build-runtime.sh` and `setup.sh`); the runtime image and container-only installs never see it. Go was the runner-up; its spawn advantages are covered by `setpriv`, `setsid` and a cgroup write. T2 settles the one unknown: `AF_VSOCK` from .NET (a custom `EndPoint` serialising `sockaddr_vm`, family 40).

## 3. Security model of the VM backend

**The boundary.** Each machine is a guest kernel with exactly: `vda` the shared read-only root, `vdb` its workspace, `vdc` its layer (kept keys), a read-only boot-secret disk (`host/boot-secret`, 4 KiB, found by its virtio serial; below), one virtio-vsock (CID 3; hybrid vsock is per VM), a balloon with free-page reporting (no inflation), and virtio-rng. No NIC, no virtiofs, no passthrough, and **no serial or console** (`--serial off --console off`, the probe boot included: its marker is its `Hello`, since a console would put guest text on the VMM's stdout) (F12).

**On the host, per machine (D3):** one `cloud-hypervisor`, a direct child of the sandbox service's process inside the service's container, so with the service's uid, its groups plus `kvm`, CapEff 0, NoNewPrivs 1, Docker's seccomp and AppArmor and the container's read-only root. The spawn gives it an empty environment, umask 077, `nice` 10 and `oom_score_adj` 500 (§5, T2). CH's own seccomp filter is on (never relaxed) and stacks on Docker's; `--landlock` scopes its files to the kernel (read), every `--disk` path (read-write, whatever `readonly=on` says: CH's landlock rules give each disk `rw`, so the root image included) and the vsock socket's parent folder (write). Landlock limits files only: CH adds the vsock socket's folder to its own rules, and its landlock ABI (V3) does not restrict `connect(2)` (T1 row 8). Docker's seccomp refuses `io_uring_setup`, so CH falls back to another disk backend; that backend drops guest discards (D5; T7 records the timing).

**The walls are mounts, not modes (D3).** The VMM shares the service's uid inside its container, so file modes separate nothing between them. What a VMM must not write is kept off writable mounts: `root.img`, `root.json`, `bin/` (cloud-hypervisor) and the kernel live in `<VmDirectory>/shared/`, which `compose.microvm.yaml` binds **read-only** into the service container over the read-write egress bind; per-machine folders `k/<id16>/` stay read-write. So landlock's `rw` on the root image meets a read-only mount. CH's write access to `sock/` means a VMM can plant a symlink there, so every open the service makes inside `sock/` refuses to follow symlinks (`O_NOFOLLOW`, and the unlink of a stale socket checks it is a socket; T6). When a VMM exits unasked, the service logs one line with its exit code or signal, never guest text (its stdout and stderr are drained and dropped).

**Limits (D3).** A VM's memory is its guest RAM (`MemoryMb`) plus the VMM's overhead (about 5 MiB measured; `VmOverheadMb` = 256 stays the reservation), its CPU its vCPU count (`Cpus`); a guest cannot make the VMM spawn tasks. The container's `mem_limit` (with `memswap_limit` equal, so no swap) and `cpus` bound the service and all its VMs together; per-VM `MemoryMax`, `CPUQuota` and `TasksMax` do not exist, because the container's `/sys/fs/cgroup` is read-only. Admission reserves `MemoryMb + 256` MiB per VM against `TotalMemoryMb`, which the doctor requires to be set and at least 512 MiB below the container's `memory.max`, so the cap is never reached by VMs that admission let in; should it be reached, the kernel's OOM killer prefers a VMM (`oom_score_adj` 500) to the service. If the container has no memory cap that fits, the backend does not run: no path runs VMs without a bound.

**Shared, `<VmDirectory>/shared/`:** `root.img`, `root.json`, `bin/` (`cloud-hypervisor`, `vmlinux`, `versions.env`). Written on the host only (`build-root.sh`, `fetch.sh`, as the account); read-only in the service's container (D3).

**Per key, three folders under `<VmDirectory>/k/<id16>/` (0700) (F4, F14, F21):**

| Folder | Who writes | Holds | Lifetime |
|---|---|---|---|
| `disks/` | the VMM (landlock) | `workspace.img`, `layer.img` | `workspace.img` until `DeleteWorkspace`; `layer.img` until the machine is replaced |
| `sock/` (owned by the egress placement) | the VMM, the service | `v` (CH's hybrid vsock), `v_3128` (the egress listener), both 0700 (made under umask 077; inside the container the mode separates nothing, §3) | made before boot (a stale `v` is unlinked), deleted after a confirmed stop |
| `host/` | the service only | `key`, `machine.json` (`{ imageId: 64 hex, kind, created }`, validated), `checkpoints/`, `backup/workspace.img` (the daily frozen copy, §5), `boot-secret` (per boot, the only file here a VMM reads: its own, as a read-only disk), `compromised` (a takeover's quarantine, §5) | `machine.json` with the machine; `boot-secret` from spawn until the first `Hello`; `key`, `checkpoints/`, `backup/` and `compromised` with the workspace |

Under D3 the VMM and the service see the same paths (the VM folder is inside the service's egress bind), so `sock/v` and `sock/v_3128` are opened by their service-side paths only; no host process opens a socket in `sock/`. The doctor checks that the service-side path of `sock/v_3128` fits `sun_path` (108 bytes).

**vsock ports:**

| Direction | Port | Listens | Connects | Purpose |
|---|---|---|---|---|
| host → guest | 600 | the guest agent (root) | the service, through `sock/v` + `CONNECT 600\n` (CH's `OK …\n` reply bounded to 32 bytes) | `Hello`, `Exec` |
| guest → host | 3128 | the service at `sock/v_3128` | the guest forwarder (any guest process can) | egress, framed to the core as today |
| guest → host | any other | nobody | — | refused by CH |

**The agent's authentication** (F19, and a per-boot secret). Port 600 is below 1024, so only guest root can bind it; the agent closes unread any connection whose peer CID is not 2, so no guest process can ask it for a root exec over vsock loopback. Peer CID 2 is any process that can connect to `sock/v`, and inside the service's container that includes an escaped VMM of another machine. So each boot has a secret that reaches the guest on a channel only that machine's VMM has. A first-come `Hello` would not do: an escapee in machine A can reach B's `sock/v`, poll it, win the race at B's boot and bind B's agent with its own secret. Instead the launcher writes 32 random bytes to `host/boot-secret` (B's own folder, which no other VMM's landlock rules reach) and attaches it as a read-only virtio-blk disk; `guest-init` (root) reads it once and hands it to the agent over an inherited fd, never in an argv, an environment or a file in the merged root, and removes the device node. The agent accepts only a `Hello` carrying that secret, and an `Auth` with it as the first frame of every later connection, both compared in constant time; anything else is closed unread, so a wrong first peer never binds. The launcher unlinks the file after its `Hello`, and keeps the secret in memory only (the service is non-dumpable, and VMs die with it). This replaces the earlier "never on a disk" rule, which meant a disk others could read. `AlreadyBound` (a peer with the right secret bound first) can now only mean B's VMM or its folder was compromised, so it is treated as one: the VM is killed and the key quarantined (§5). What the secret does not cover: an escapee for machine A can still connect to B's `sock/v_3128` and make egress requests under B's key (the core's approval rules still apply to each request), and can signal the service, which shares its uid (a denial of service). Root in a person's own guest (the agent has sudo there) can replace the agent and read the secret before `guest-init` removes the device, or from the agent; that is that person's own machine, so the host trusts nothing a reply says beyond it. **Frame limits per direction (F9):** host → guest `Exec` header ≤ 256 KiB (a command may be 32,000 bytes and `ZipArgv`'s script exceeds 4 KiB), stdin frames ≤ 64 KiB; guest → host frames ≤ 64 KiB, `Exit` and `Error` carry an int only; every read is under the request's deadline; an unknown or oversized frame ends the command as `Lost` and closes the connection. A lying agent harms only its own machine (idle lies are bounded by `AwakeHours`; a freeze lie yields a crash-consistent undo point of its own workspace).

**Inside the guest.** Commands run in cgroup `/sys/fs/cgroup/work` with `memory.max` = `MemoryMb − 128` MiB and `pids.max` = `PidsLimit`, so a memory hog is killed inside `work` and the agent keeps answering (F13); `MemoryEventsPath` = `/sys/fs/cgroup/work/memory.events` (the containers' format). Host-issued root execs (freeze, sleep, busy count, the group killer) run in cgroup `infra`. The agent starts the forwarder as uid 10002 in `infra` and restarts it when it exits, so 10001 can neither signal it nor take port 3128 (F11). If the agent exits, `guest-init` powers the VM off; the VMM then exits by itself and the next command boots it (F13). `guest-init` applies from the read-only lower `kernel.io_uring_disabled=2`, `kernel.unprivileged_bpf_disabled=1`, `kernel.dmesg_restrict=1` and `kernel.perf_event_paranoid=3`, masks `/etc/ld.so.preload` with `/dev/null`, and mounts the lower read-only at `/run/meshstead/ro`; every host exec's agent, `catatonit`, `setpriv`, `setsid`, `sh` and `bash` are run from there, through the lower's own loader (`<lower loader> <lower binary>`, cwd `/`), and the host's scripts as `<lower loader> <lower bash> <script>` (F18; T2, T6).

**A hostile guest against the VMM** attacks CH's virtio code. An escape lands as the sandbox uid inside the service's container, under CH's seccomp and landlock and Docker's seccomp and AppArmor, with no capabilities. Its files are what landlock gives it: its own `disks/` and `sock/` read-write, and the root image and kernel, which it cannot change because `shared/` is a read-only mount (above), never `host/` (undo points and the stored key stay out of reach, as today no agent can reach an undo point, `Checkpoints.cs:20-23`). Its `connect(2)` is not confined (above), so it can reach every unix socket it can name in the container: other machines' `sock/v`, where it cannot bind or drive the agent, since the secret reaches each guest only on that machine's own disk from a folder its landlock rules do not cover (above), and their `sock/v_3128`, which makes egress requests under their keys. **The engine socket is hidden:** under microVM, `compose.microvm.yaml` shadows the base file's `/run/podman` bind with an empty read-only mount. Without that shadow every wall listed here is void, since an escapee would start a container as the sandbox account through Podman and reach everything the account owns; the shadow is therefore a security requirement, checked by the doctor (check 5) and by T8 row 8. It shares the service's uid: the service is non-dumpable, so its memory, its `/proc/<pid>/environ` and ptrace are closed, and every child the service spawns (VMMs, `mkfs.ext4`, `cp`) gets an empty environment. It can still signal the service (a denial of service). Per-machine host uids need root: not in this plan.

**PID 1 and the tokens.** With the base file's `init: true`, PID 1 is `docker-init`: the same uid, dumpable, and its environment holds the service's tokens, so `/proc/1/environ` is open to anything with the service's uid that can reach `/proc`. T6 therefore runs the service as PID 1 under the override (`init: false`): it sets itself non-dumpable as the first statement of `Main`, before any child and before the doctor's probe boot, reaps its own children (VMs still die with the container), and exits with a code on a failed start instead of aborting. That is not yet shown viable: the base file's comment records that dotnet as PID 1 spun on its own abort, which is why `init: true` is there. T6 row 14 decides it. If that row cannot pass, `init: true` stays and the plan says plainly: the tokens are readable from `/proc/1/environ`, and only landlock stands between a VMM escapee and them (T6 records whether CH's rules reach `/proc`).

**The service's own reach.** It stays in Docker as the sandbox uid, `cap_drop: ALL`, `no-new-privileges`, read-only root, Docker's seccomp and AppArmor. New, only where `setup.sh` enabled it: the device `/dev/kvm` and the `kvm` group (D3). No host bus, no `/run/user`, no `pid: host`, no AppArmor change; the new binds narrow its reach (`vm/shared/` read-only, `/run/podman` shadowed). Under microVM its reach on the host is the egress folder and `/dev/kvm`: no engine socket. Under containers it keeps the Podman socket, which is full control of the sandbox account, as today; the README says so.

**Privacy.** A person's, a room's and a scratch machine are different VMs with different folders; they share only the read-only root image. **Secrets:** none of the service's enter a guest (no sandbox token, no egress token: the service writes the preamble on the host); the only secret in a guest is its own boot secret; the kernel command line carries only `meshstead.profile=person|room|scratch|probe` and sizes.

**The root image and file capabilities (F10).** The image keeps today's floor of commit 4576fdc: file capabilities on `newuidmap`/`newgidmap`, no setuid program but `sudo`. The build does not use `podman export`: it runs `mkfs.ext4 -d` over the VM-only guest image (§2: the runtime image plus the agent and catatonit) mounted inside the rootless user namespace (owners 0 and 10001 as they are); if `mkfs` does not carry `security.capability`, `debugfs ea_set` writes it. T1 row 1 asserts both.

**Profiles in the guest** (D1, D2). Every profile has user namespaces and nested Podman (`netns="host"`, `vfs`, so no netfilter is needed: T1 row 6). Person: sudo as today, NNP off. Room: `/etc/sudoers.d/agent` and `/usr/bin/sudo` bound over by an empty file from the lower at every boot (an exec of sudo fails, 126), root-owned system paths (Task 6a), NNP off so file-capability `newuidmap` works. Scratch: NNP on (`setpriv --no-new-privs`), sudo bound over, tmpfs upper. The agent-dirs grant runs in `guest-init` for `person`, before the agent listens; the doctor requires the root image's `meshstead.system-paths=root` label, so the lifecycle needs no label gate (F20).

## 4. Egress over vsock

The forwarder stays on guest `127.0.0.1:3128`, with every proxy variable, `apt-proxy.conf`, `pip.conf` and `npmrc` unchanged; `deploy/egress-forwarder.py` gains `MESHSTEAD_EGRESS_VSOCK=2:3128`, which opens `AF_VSOCK (2, 3128)` instead of the unix socket. CH turns that into a connection to `sock/v_3128`, where the service listens with the unchanged `EgressSockets` per-connection code (attempt cap, open cap, one head read, the core's verdict, tunnel or pass-through, half-close). The key in every preamble is the socket's: one VM, one folder, one socket, as today. The placement owns `sock/` only, so a close never touches a disk (F4). The egress start sweep already skips names that are not keys; `vm` joins the names it does not warn about (T6). Approval cards and the Network line come from the core, unchanged.

## 5. Lifecycle and state

- **Root image:** one `vm/shared/root.img` with `vm/shared/root.json` (`imageId`, the image labels, `guestProtocol`), replaced together by rename. Both are written on the host (the folder is read-only in the service's container). A running VM keeps its old file open; a sleeping machine whose `machine.json` `imageId` differs gets a new layer at its next wake; a running one is replaced once its commands end (today's image-id rule). No versions folder, no sweep.
- **One machine per scope**, as today: `p-` and `r-` are kept (`Persists`), `s-` is removed after its run. "Keeps its writable layer" means `layer.img` (the overlay upper of `/`) survives sleep, so apt and pip installs stay; `/tmp` is lost at sleep.
- **Workspace state is independent of the machine (F21).** `RemoveAsync` deletes `layer.img` and `machine.json`, never `disks/workspace.img`, `host/key` or `host/checkpoints/`. A fresh `workspace.img` is made only when the key has no workspace state at all; an image missing beside undo points or a `.partial` is the error `This workspace's disk is missing; restore an undo point or delete the workspace.` (F22).
- **Wake** = boot (0.16-0.21 s measured) + `Hello`, which returns `{ protocol, workspace: ok|unmountable }`. A `Hello` timeout with the VMM alive is the command's error, and the layer stays; a layer is replaced only when the VMM exited by itself before `Hello`, or on the second consecutive failure (F16). A protocol mismatch is never a heal (F15): the doctor compares `root.json`'s `guestProtocol` and says `The runtime image is older than this sandbox; run deploy/build-runtime.sh.` `unmountable` gives the command `This workspace's disk could not be mounted; restore an undo point or delete the workspace.` and never heals (F23).
- **The VMM process (D3).** The service spawns each VMM under the key lock, one per key, and keeps it in its own table; `ListAsync` and `IsGoneAsync` read that table and the child's exit, nothing outside the service. A machine is running while its child is alive. Stopped is confirmed only by the reap (`WaitForExitAsync`).
- **Sleep** = a root exec of `guest-sleep` (`fstrim -a; sync`, then a power-off through `/proc/sysrq-trigger`, `u` then `o`: the image has no `poweroff`), the VMM exited within 5 s, else the service kills it (`SIGKILL`), then confirmed by the reap (a frozen filesystem hangs `fstrim`; the kill covers it). Task 2's rules are unchanged: the idle pass, `AwakeHours`, admission reserving `ReserveBytes` = `MemoryMb + 256` MiB per VM against `TotalMemoryMb`. Idle = no process in `work`'s subtree but the rootless Podman pause process (`guest-busy`, from the lower, prints the count; its name is `podman`, or `catatonit -P` when Podman finds a catatonit, T2). A machine kept awake gets a guest cache drop each idle pass, and free-page reporting returns the memory.
- **Frozen copies (F22, F23).** One primitive serves undo points and the daily backup copy, run by the service **under the key's lock**, so no command runs and a sleeping machine cannot wake during it. For a running machine: `sync -f /workspace` and `fsfreeze -f` through the guest agent (root execs, 10 s bound); a failed or timed-out freeze is `CheckpointState.Failed` and nothing is copied (a running, unfrozen disk is never copied); then `cp --reflink=auto --sparse=always` to `<target>.partial`, fsync, rename; the thaw in a `finally`, after a success, a failure or a timeout of the copy alike (10 s bound, then the VMM is killed: never left frozen). A sleeping machine's image is copied as is. A command that arrives meanwhile waits for the key lock within its budget, and ends `NotStarted` if the budget runs out first; it never reaches the exec phase, so it never ends `Unanswered`, never calls `RemoveIfAlone` and never replaces `layer.img`. `*.partial` files are swept at every copy and at start.
- **Undo:** a frozen copy to `host/checkpoints/<id>.img`. Restore, after the preempt has confirmed the machine off: copy the checkpoint to `disks/workspace.img.partial` and fsync; hard-link `workspace.img` to the before-undo checkpoint when one is wanted; rename the `.partial` over `workspace.img`; fsync both folders. There is never a moment without a `workspace.img`, and `HalfRestored` cannot happen here. `KeepCheckpoints`/`CheckpointDays` prune as today.
- **Disk:** sparse images, with `fstrim` at every sleep (measured back to 71.8 MB with `io_uring`; in the service's container `io_uring` is refused, discards are dropped and images only grow: D5, measured in T6a). Below `VmFreeFloorGb` free on the VM folder's filesystem, snapshots fail (`Failed`) and `/status` warns `The disk that holds the machines has {n} GB free; undo points are not taken below 5 GB.` A full host disk gives guests I/O errors (T1 row 9 records what ext4 does).
- **Backups (F29):** once a day, at `Sandbox:BackupCopyHour`, the service makes a frozen copy of every `p-`/`r-` workspace to `host/backup/workspace.img` (the rename replaces yesterday's). A frozen filesystem writes nothing, so the copy is crash-consistent; the machine's commands wait for the copy's seconds (the README says so). `deploy/backup-workspaces.sh`, run by cron as the sandbox account after that hour, only archives copies already renamed into place (`tar --sparse -czf`, never a `.partial`) and prints each copy's age; it talks to no VM, needs no pause step and no `curl`. One more full copy per kept key sits on disk (free with reflinks; O1 counts it). Layers are not backed up, as today. The alternative trigger, an endpoint the cron script calls, is not taken: the service's network is internal and the sandbox token would have to reach cron.
- **Crash recovery:** a VMM that dies is reaped by the service and logged with its exit code or signal; a command in flight ends `Lost`; the next command boots it (journal replay, 341 ms). What CH does on a guest reboot or a guest panic is settled in T2.
- **Takeover quarantine.** `AlreadyBound` at a boot (§3) or a symlink in that machine's `sock/` means its VMM or folder was compromised: the service kills the VM, discards `layer.img`, writes `host/compromised`, logs one loud line, and never boots that key again by itself; its commands get `This machine was stopped because its guest agent was taken over; an administrator must look at the log.` The doctor reports each quarantined key as a warning. Removing `host/compromised` (the README says how) releases it; the workspace image stays, and a fresh layer is made.
- **The service's own end (D3).** Stopping, restarting or crashing the sandbox service ends every VMM with the container: the same crash path for every running machine. T1 measured it with a guest writing and syncing in a loop: no VMM left, `e2fsck -fn` clean on both disks, and after the journal replay every synced file present. Nothing is left running to adopt at the next start.
- **Start pass:** the selected backend's leftovers are swept (machine state only, such as stale `v` sockets); under microVM nothing of its own can still run, since its VMMs died with the previous container. **The other backend's running machines (F26):** `setup.sh` stops the account's workspace containers before it enables the override, and under microVM the service has no engine to start one; under containers the service has no `/dev/kvm`, so no VM can run.
- **Admin visibility:** `SandboxStatus.Machines` = `{running} running ({reservedMb} MB reserved), {asleep} asleep, {diskGb} GB on disk`, shown on Admin → Sandbox for either backend.

## 6. The doctor, the fallback, install and upgrade

`MicroVmDoctor.CheckAsync` runs these in order, from inside the service's container (D3); the first failure is the reason shown, with its fix:
1. `VmDirectory` is the account's own and 0700; the `sun_path` length fits (§3); its free space and filesystem type are reported (ext4 adds the O1 sentence).
2. The `kvm` group: the group that owns `/dev/kvm` as the container sees it is one of the service's own groups and equals `Sandbox:KvmGid` (the override passes `MESHSTEAD_KVM_GID`). Sentence: `/dev/kvm belongs to group {gid}, which the sandbox service was not given. Run deploy/vm/setup.sh again.` (a host whose `kvm` gid changed lands here).
3. `/dev/kvm` opens read-write in the service's own process and `KVM_GET_API_VERSION` returns 12. Sentence: `The sandbox can't use /dev/kvm. Run deploy/vm/setup.sh, which gives the sandbox service /dev/kvm and the kvm group.`
4. Bounds (F32, D3): `TotalMemoryMb` is set, the service's own `/sys/fs/cgroup/memory.max` is a number at least `TotalMemoryMb + 512` MiB, and `memory.swap.max` is 0. A `cpu.max` of `max` is a warning, as today. Sentence: `The sandbox service's memory cap leaves no room for its machines. Run deploy/vm/setup.sh, which sets it.`
5. `vm/shared/bin/cloud-hypervisor` and `vm/shared/bin/vmlinux` match `vm/shared/bin/versions.env`; `vm/shared/root.img` is present; `vm/shared/` is mounted read-only in the service's container; `/run/podman` holds no socket (the override's shadow, §3: `The container engine's socket is reachable from the sandbox; compose.microvm.yaml must hide it. Run docker compose --project-directory deploy up -d --force-recreate sandbox.`); `root.json` has our `guestProtocol` (and check 7's `Hello` reports the same) and `meshstead.system-paths=root`.
6. The marker `vm/migrated` exists (F24). `setup.sh` writes it, on the host and with the engine, once every container workspace (none, on a fresh install) is verified in a VM image, with the count; the service asks no engine. Sentence: `Workspaces may still be in containers; run deploy/vm/setup.sh to move them.`
7. A probe boot (after the service has made itself non-dumpable, §3): the service spawns a VMM, as for a machine, that boots the real kernel and root with `meshstead.profile=probe`, with no serial and no console; the guest answers `Hello` (its protocol) and powers off. A VMM still alive after 10 s is killed and reaped, so the check cannot hang.

No check waits for anything at boot: nothing outside the container has to be up.

**Selection.** Without the override: `containers` and `auto` → containers, with `This sandbox runs workspaces as containers, which share this computer's kernel: weaker isolation than microVMs. Run deploy/vm/setup.sh to use microVMs where this computer supports KVM.` in `SandboxStatus.Warnings`; `microvm` → the start fails with check 3's sentence; and **with the marker, the service exits non-zero** with `The sandbox was started without compose.microvm.yaml; …` (compose restarts it; D4). With the override (which always comes with the marker): `microvm` and `auto` → microVM when every check passes, else **the service exits non-zero with the failing check's sentence** (D4: never containers over migrated workspaces); `containers` → the start fails with `This sandbox was started with compose.microvm.yaml, which hides the container engine; remove it from COMPOSE_FILE to run containers.` `SandboxStatus.Isolation` = `microvm|containers`; Admin → Sandbox shows `Isolation: microVM (each machine has its own kernel)` or `Isolation: containers (shared kernel)`, with the reason. The choice is per installation, not per room or chat: the two backends store workspaces differently, so switching is a migration (D4).

**Compose (F33, F30).** `deploy/compose.microvm.yaml` is an override, used only where `setup.sh` enabled it. It holds, and only these (D3; §3 for the read-only bind):
- `devices: ["/dev/kvm:/dev/kvm"]` and `group_add: ["${MESHSTEAD_KVM_GID:?…}"]`;
- `mem_limit: "${MESHSTEAD_SANDBOX_LIMIT_MB:?…}m"`, `memswap_limit` the same, and `cpus: "${MESHSTEAD_SANDBOX_CPUS:?…}"`, in place of the base file's `512m` and 1 CPU, which fit the service alone; the VMs live inside these caps;
- one read-only bind, `<EgressDirectoryOnHost>/vm/shared` → `<EgressDirectory>/vm/shared` (long form, `read_only: true`, `create_host_path: false`), over the read-write egress bind;
- the engine socket's shadow: a read-only bind of the empty folder `<EgressDirectoryOnHost>/vm/shared/empty` at `/run/podman`, the base file's target, so compose's merge by target replaces the Podman bind (§3: a security requirement);
- `environment: Sandbox__KvmGid: "${MESHSTEAD_KVM_GID:?…}"` (doctor check 2) and `init: false` (§3, PID 1; T6 row 14 decides it, and if that row fails the override leaves `init` alone).

The per-machine folders need no volume of their own: the VM folder, `<EgressDirectory>/vm`, is inside the egress folder the base file already binds read-write (the sandbox uid's, 0700), at the same path for the service and every VMM, and `setup.sh` makes `vm/` 0700, owned by the sandbox uid. A `Sandbox:VmDirectory` moved out of the egress folder needs its own read-write bind in the override (long form, `create_host_path: false`, the same path on both sides), with `shared/` still bound read-only over it. Either way the service's exit ends the container and every VMM in it. `setup.sh` sets `COMPOSE_FILE=compose.yaml:compose.microvm.yaml` in `deploy/.env` and adds the override to the boot unit's command. The README's commands pass `-f deploy/compose.yaml`, which ignores `COMPOSE_FILE`, so T6 changes them to `docker compose --project-directory deploy …`. Under the marker, a service started without the override refuses with `The sandbox was started without compose.microvm.yaml; run docker compose --project-directory deploy up -d sandbox.`. `backup.sh` touches only `postgres` and `core`, so its `-f` stays. The minimum is Docker Compose v2, as today.

**`deploy/vm/setup.sh` (F31)** (sudo, idempotent; the account comes from `MESHSTEAD_SANDBOX_UID` in `.env`):
1. Checks `/dev/kvm` and the architecture (x86_64 only, for now). If `/dev/kvm`'s group is 0 (a `root:root 0666` host), it refuses: `/dev/kvm belongs to group 0, not a kvm group; giving the sandbox root's group is not allowed. Give /dev/kvm a kvm group (your distribution's KVM setup does) and run this again.`
2. Says that stopping the sandbox service for the migration ends every running workspace and any commands in flight, and asks (`--yes` skips the question).
3. Writes to `deploy/.env`: `MESHSTEAD_KVM_GID`, the group that owns `/dev/kvm`, every run; when unset or 0, `MESHSTEAD_SANDBOX_MEMORY_MB` (`TotalMemoryMb`; half the host's memory, in whole GB) and `MESHSTEAD_SANDBOX_CPUS` (the host's CPUs less one, at least one); and `MESHSTEAD_SANDBOX_LIMIT_MB` = `MESHSTEAD_SANDBOX_MEMORY_MB` + 512, every run. The account's groups and user session are not touched.
4. Makes `vm/`, `vm/shared/` and the empty `vm/shared/empty/` (0700, owned by the sandbox uid).
5. Fetches and verifies cloud-hypervisor and the kernel (or takes them from `--from <dir>`).
6. Runs `build-runtime.sh`.
7. Stops the sandbox service and the account's running workspace containers (F26; it uses the engine on the host, as the account), migrates the workspaces (T13), and writes `vm/migrated` with the count once every one verified.
8. Enables the override.
9. Runs `docker compose --project-directory deploy up -d --force-recreate sandbox`: the device, the group and the caps take effect only in a new container.

Its evidence is the owner running it twice on the test host, with both outputs in the PR. It takes no `--vm-dir`: a moved `VmDirectory` also moves the override's binds, so it uses the default and says so.

**Upgrade:** step 4 of "The sandbox" becomes `deploy/build-runtime.sh`. It builds the runtime image, then, when `vm/` exists, the VM-only guest image (`deploy/vm/guest-root.Dockerfile`) and the root image from it (`build-root.sh <guest image> <vm-dir>`), and fetches cloud-hypervisor or the kernel when `versions.env` changed. For the release, `versions.env` is the manifest; this plan needs no ihnt.dev service.

## 7. Tests

- **Skips:** `KvmFixture` builds the VM-only guest image and its root image, then runs the `/dev/kvm` probe and a probe boot once (the code T8's checks 3 and 7 reuse). Each VM row calls `kvm.RequireOrSkip()`, which skips with the failing check's sentence, or fails when `MESHSTEAD_REQUIRE_KVM=1`.
- **Where VMMs run in tests (D3):** the VM suites run as the test account, each VMM a child of the test process, as it is of the service in production; no systemd. The service-container shape (`cap_drop: ALL`, read-only, Docker's seccomp and AppArmor with `io_uring` refused, `/dev/kvm`, `group_add`, the caps, `shared/` read-only, `/run/podman` shadowed) is `ServiceShapeFixture` (T6): the real service image with the override. These run in it: T6 rows 12-14, T6a, all of T7, T8 rows 6 and 8, T10 rows 1, 3, 4, 7, 9 and 10 (crash consistency and frozen copies), T11 rows 1 and 5 (sleep), T13 rows 4 and 5 (the daily copy).
- **GitHub Actions (no KVM assumed):** builds everything, including the AOT agent; runs the neutral suite, `BackendLayoutTests`, and the codec, accept-filter, argv, spawn and path rows. The VM rows skip with the sentence. Whether GitHub's runners expose `/dev/kvm` for this repo is unverified; it is optional.
- **Mutation proofs:** full on T2, T4a, T4b, T6, T8 and T9-T13; sampled (about 6) on T4c, T5, T7, T14 and the UI.
- **Rows that must prove their precondition:**
  - T2 row 3: a control listener proves vsock loopback works; otherwise the row is a recorded skip and the unit row covers the accept path.
  - T10 row 1: the write is synced, and the check boots the restored image.
  - T10 rows 9-10 and T13 rows 4-5: a `RunnerDelays` hold inside the copy makes the race deterministic.

---

## Phase A: burn the unknowns (new files only; no product change)

### T1 [Opus]: the exec types, the guest kit, the boot harness, the D3 gate

**Status:** done (`feat/microvm-t1-guest-kit`). Rows 1-9 and 11 passed under its `systemd-run` harness; row 10 failed and D3 was decided as option B on T1's option-B check (row 10 below). Where a row's meaning changes under B it says so. Its findings that later tasks carry: catatonit and the pause process's name (T2, T11), `e2fsprogs` in the service image (T6), the lower's binaries loading their loader from the merged root (T2, T12), a guest reboot or panic (T2), and row 8's wording. Its review round changes `MachineFolders` for the `shared/` layout (§3: root image, `root.json`, `bin/` and kernel in `<VmDirectory>/shared/`).

**Files:**
- Create: `src/Meshstead.Sandbox.Abstractions/{Meshstead.Sandbox.Abstractions.csproj,Exec.cs}` (`ExecUser`, `IPendingExec`, `IExecSession`, `ExecRead`)
- Create: `deploy/vm/{versions.env,fetch.sh,build-root.sh,guest-init,guest-sleep,guest-busy}`
- Create: `src/Meshstead.Sandbox.MicroVm/{Meshstead.Sandbox.MicroVm.csproj,VmmUnit.cs,VmmArgv.cs,MachineFolders.cs}`
- Create: `tests/Meshstead.Sandbox.MicroVm.Tests/{KvmFixture.cs,BootHarnessTests.cs,VmmArgvTests.cs}`, `tests/deploy/service-bus-check.sh`, `tests/Meshstead.Sandbox.Tests/BackendLayoutTests.cs`
- Modify: `deploy/sandbox-runtime.Dockerfile` (the three scripts to `/usr/local/libexec/meshstead/`, `e2fsprogs`, `iproute2`, label `meshstead.guest=1`; **not** `catatonit`: with it in the image, rootless Podman's pause process in a container machine becomes `catatonit -P`, the container idle pass (`IdleProcesses.Pause` = `podman`) never lets the machine sleep, and `MachineProfileTests.a_woken_machine_runs_a_nested_image` went red; T2 carries it), `Meshstead.slnx`

**Interfaces:** Produces:
- `VmmArgv.For(VmmSpec spec, PathMap paths)`: host paths for cloud-hypervisor, service paths for the service. Under D3 the two are the same (the VMM runs in the service's container), so T2 passes the identity map and deletes `PathMap`.
- `VmmUnit.StartAsync/StateAsync/StopAsync/KillAsync/ResultAsync(string unit)`, over `systemd-run` and `systemctl --user`. Shipped for the gate and the harness only; **T2 replaces it** with direct-child spawning (`VmmProcess`) and deletes it.
- `MachineFolders.For(string vmDirectory, string prefix, string key)` (`Disks`, `Sock`, `Host`) and `MachineFolders.CreateSparseExt4(string path, int gb)`.
- `build-root.sh <image> <vm-dir>`.

**Behaviour:**
- `build-root.sh` runs as the account, rootless (§3). It writes `root.img.partial` and `root.json.partial`, then renames both.
- `guest-init` (bash, absolute paths) sets up the guest: proc, sys, devtmpfs, cgroup2 (`work`, `infra`), tmpfs `/run` and `/tmp`, `lo` up, the lower at `/run/meshstead/ro`, the layer (or tmpfs) as the overlay upper over `/` with `pivot_root`, `vdb` at `/workspace` (noatime), hostname, hosts and sysctls.
- With `meshstead.test=1`, `guest-init` runs the script on `/dev/vdd` (a test disk) and powers off.

**Rows** (each mutation turns its row red):
1. `the_root_image_keeps_owners_modes_and_file_capabilities`: `debugfs` shows `/usr/bin/sudo` 04755 0:0, `/var/lib/meshstead-containers` 10001:10001, `/usr/local/bin` 0:0 0755, `security.capability` on `newuidmap` and `newgidmap`, and the setuid files are exactly `sudo`. Mutations: `tar --owner=0`; drop the xattr step.
2. `a_guest_boots_with_lo_and_the_clock`: cold boot to the marker in under 1 s, `lo` up, the guest's wall clock within 2 s of the host's (ms recorded). Mutation: no `ip link set lo up`. The clock line is a recorded fact.
3. `node_and_python_start_in_the_guest`: times recorded.
4. `two_guests_run_at_once`: each reads its own `vdb` marker. Mutation: one fixed socket path.
5. `memory_max_holds_when_the_guest_touches_all_ram`: the hog is killed inside the guest, the unit stays alive, `memory.peak` ≤ `MemoryMax`. Mutation: no 256 MiB overhead. Under D3 there is no per-VM `MemoryMax`, so T2 deletes this row with `VmmUnit`. What it showed still holds: a guest that touches all its RAM is killed inside the guest, and the VMM's peak is its guest RAM plus a few MiB. The bound on all VMs together is the option-B check (e).
6. `nested_podman_runs_in_the_stock_kernel`: as 10001 with file-cap `newuidmap`, `podman run --rm alpine echo hi` and a 2-step build. **A failure stops the plan and goes to the owner:** our own kernel is a release burden, not an automatic task.
7. `idle_cpu_is_near_zero`: 60 s idle stays under 1 % of one core (bash init; re-measured in T6).
8. `landlock_allows_a_guest_connect_to_a_socket_another_process_made`: the test listens at `sock/v_3128`, and the guest's `AF_VSOCK (2, 3128)` round-trips under `--landlock`. Mutation: no `--landlock` in the argv (the one honest mutation: landlock without `sock/` cannot fail, see the next sentence). This row shows the guest's connect **works** under landlock, not that landlock **confines** connect: cloud-hypervisor adds the socket's folder to its own landlock rules, and its landlock ABI (V3) does not restrict `connect(2)` (§3).
9. `a_full_host_disk_is_an_error_in_the_guest_and_clean_after`: `disks/` sits on a 256 MB `fuse2fs` mount; the guest's write fails; after space returns the guest boots and its own `fsck -n` is clean. This is a recorded behaviour that sets `VmFreeFloorGb`; without `fuse2fs` the row skips with a sentence.
10. **The D3 gate.** As first written, `service-bus-check.sh` drove the account's user manager from the service-shaped container; it **failed** (2 of 9; it needs `apparmor=unconfined` and `pid: host`) and D3 reopened. **Replaced, under option B,** by a check that the VMM runs as a direct child in the hardened container: one throwaway `docker run --rm` of the live service image, `--init`, the account's uid, `--device /dev/kvm`, `--group-add` the `kvm` gid (991 on the test host), `--cap-drop ALL`, `no-new-privileges`, `--read-only`, Docker's default AppArmor and seccomp, `--network none`, `--memory 3g --memory-swap 3g --cpus 2`, a writable bind of a VM folder, no `/run/user` and no `pid: host`; a small .NET driver using `VmmArgv.For` and `MachineFolders` spawns cloud-hypervisor. **It passed**, with the numbers in T1's PR body:
    - (a) boot: guest READY 438 ms after `Process.Start` (595-749 ms through `systemd-run`);
    - (b) landlock and seccomp: landlock ABI 8 inside Docker's seccomp, so `--landlock` applies; CH's filters stack on Docker's (Seccomp 2 on every VMM thread); `io_uring_setup` is refused, and CH falls back to another disk backend; no denied syscall logged; the VMM ran with CapEff 0, NoNewPrivs 1, groups 991 and the account's;
    - (c) hybrid vsock both ways: guest to container through `sock/v_5000`, container to guest with `CONNECT` and a reply in 4.0 ms;
    - (e) a hog guest (2 GiB, 2 vCPU) stays inside the container's caps: guest OOM kill inside the guest, container peak 2,152,693,760 bytes under 3 GiB, no container OOM, CPU throttled at the 200 % quota, the host unharmed;
    - (f) idle: 0.131 % of one core;
    - (g) the container's `/sys/fs/cgroup` is read-only: no per-VM cgroup; `nice -n 10` works;
    - (h) stopping the container with a guest writing and syncing kills every VMM, and both disks are `e2fsck` clean after a journal replay, with every synced file present.
    T6 row 12 makes this a test with the real override.
11. CI: `the_vmm_argv_is_pinned`, `the_unit_properties_are_pinned` (T2 replaces it with the spawn's pins), `no_key_text_in_names_or_argv`. The argv uses host paths only, distinct from the service paths in the fixture; it has `readonly=on`, `direct=on`, `image_type=raw`, `--vsock cid=3,socket=…/sock/v`, `--landlock`, `--serial off --console off`, `--balloon size=0,free_page_reporting=on`, no `--net` and no `--api-socket`. Mutations: build the argv from service paths; put the key in the unit name. T2 changes one pin for D3: the host and service paths become one. `--api-socket` stays absent.

**Owner sees:** the PR body's numbers, the gate's failed output and the option-B check's. Commit `feat(sandbox): a microVM guest kit and boot harness`.

### T2 [Opus, deep]: the guest agent and its protocol

**Files:**
- Create: `src/Meshstead.GuestProtocol/{Frames.cs,GuestPorts.cs,GuestLimits.cs}`, `src/Meshstead.GuestAgent/{Program.cs,ExecHost.cs,VsockListener.cs,Forwarder.cs,BootSecret.cs}`, `src/Meshstead.Sandbox.MicroVm/{GuestClient.cs,VmmProcess.cs}`
- Create: `tests/Meshstead.Sandbox.MicroVm.Tests/{GuestAgentTests.cs,FrameCodecTests.cs,AcceptFilterTests.cs,VmmProcessTests.cs}`
- Delete: `src/Meshstead.Sandbox.MicroVm/VmmUnit.cs`, `PathMap` (the identity under D3), T1's unit-property rows and T1 row 5 (per-unit `MemoryMax`)
- Modify: `VmmArgv.cs` (one path map), the T1 rows that used `VmmUnit`
- Create: `deploy/vm/guest-root.Dockerfile` (§2: `FROM` the runtime image; the pinned AOT stage with `-p:NuGetAudit=false`, to `/usr/local/libexec/meshstead/guest-agent`; catatonit to `/usr/local/libexec/meshstead/catatonit`). `deploy/sandbox-runtime.Dockerfile` and the README's build command stay as T1 left them.
- Modify: `deploy/vm/guest-init` (`catatonit` as PID 1, the agent as its child with the secret on an inherited fd, the `/etc/ld.so.preload` mask, a sysrq power-off when the agent exits), `deploy/vm/build-root.sh` and `KvmFixture` (build from the guest image)

**Interfaces:**
- Frames are `[type:1][length:4 BE][payload]`. Types: `Hello` (the boot's secret, 32 bytes; only the secret from the boot disk binds), `Auth` (the secret: the first frame of every later connection), `Exec` (JSON: `argv`, `user` = `agent|root`, `env`, `cwd`), `Stdin`, `StdinEnd`, `Stdout`, `Stderr`, `Exit(int)`, `Error(int code)`.
- `GuestLimits` as in §3; `GuestProtocol.Version` = 1.
- Produces `GuestClient.HelloAsync(string sockPath, BootSecret, CancellationToken) → Bound | AlreadyBound` and `GuestClient.PrepareExecAsync(string sockPath, BootSecret, ExecUser, IReadOnlyList<string> argv, IReadOnlyList<string> env, CancellationToken) → IPendingExec`. Prepare = connect, the `CONNECT` handshake and `Auth`; start = send `Exec`.
- Produces `VmmProcess.StartAsync(VmmSpec, CancellationToken)`: write `host/boot-secret`, spawn with it as a read-only disk, send `Hello` with that `BootSecret`, unlink the file; on `AlreadyBound` it kills the VMM and throws `GuestTakenOverException`. `StopAsync`, `KillAsync`, `Exited` (the reap), all without systemd.

**Behaviour:**
- **The launcher (`VmmProcess`, D3), here rather than in T6** so that every VM row from T2 on runs on the product's launcher, the secret's kill path is real code in this task, and nothing after T1 needs `VmmUnit` or linger; the cost is a larger T2, which is deep anyway. Spawn: `Process.Start` of `/bin/sh -c 'umask 077 && echo 500 > /proc/self/oom_score_adj && exec /usr/bin/nice -n 10 "$@"' sh <VmDirectory>/shared/bin/cloud-hypervisor <VmmArgv>`, with an empty environment (none of the caller's variables, so no token, reaches a VMM; the same rule for every helper the service spawns), stdin closed, stdout and stderr drained and dropped. Umask 077 comes from the spawn head, no longer from systemd's `UMask=`; CH's sockets follow it. No `--api-socket`. T1 rows 2-4 and 6-9 are re-run on this launcher, unchanged in what they assert; their numbers go in the PR next to T1's.
- **The boot secret (§3).** 32 random bytes per boot, written to `host/boot-secret` (0600) before the spawn, attached `readonly=on` with a fixed virtio serial, unlinked after the launcher's `Hello`, otherwise in the launcher's memory only. `guest-init` reads the device once, removes its node and passes the bytes to the agent on an inherited fd. The agent accepts only a `Hello` with that secret; every later connection's first frame is `Auth`, compared in constant time; a wrong or missing one is closed unread.
- **Requests.** `ExecRequest` refuses `LD_*`, `GCONV_PATH`, `LOCPATH`, `BASH_ENV` and `ENV` in `env`, and requires an absolute `argv[0]`. A root exec runs with cwd `/`. The agent's I/O does not depend on the thread pool's growth (a thread-pool minimum or epoll), and transient `accept4` errors (`EMFILE`, `ENFILE`, `ENOBUFS`, `ENOMEM`, `ECONNABORTED`) back off instead of ending the listener.
- One connection per request. `AcceptFilter.Allows(uint peerCid)` = `peerCid == 2`.
- An agent exec runs `/run/meshstead/ro/bin/sh -c 'echo 0 > /sys/fs/cgroup/work/cgroup.procs && exec /usr/bin/setsid /usr/bin/setpriv --reuid=10001 --regid=10001 --clear-groups -- "$@"' sh <argv>` (through the lower's loader, §3); scratch adds `--no-new-privs`.
- A root exec runs the same, into `infra`, without `setpriv`. The neutral group killer runs as `Root` in every VM profile.
- The agent starts and restarts the forwarder as uid 10002 in `infra`.
- **catatonit (T1 finding).** Wherever Podman can find a catatonit, its rootless pause process is named `catatonit -P`, and an idle pass that looks for `podman` never lets the machine sleep. catatonit lives only in the VM-only guest image, so container machines never see it, and there at `/usr/local/libexec/meshstead/catatonit`, outside Podman's search path, so `guest-busy` does not change either.
- **The loader (T1 finding).** A binary run from the read-only lower still takes its loader (`PT_INTERP`) from the merged root, which is the layer's. The heads are therefore started through the lower's own loader (`/run/meshstead/ro/lib64/ld-linux-x86-64.so.2 --library-path …`, the arm64 one on arm64), or row 10 shows another way that a planted loader is not run.
- **Guest reboot and panic (T1 open item).** T2 records what cloud-hypervisor does on a guest `reboot` and on a guest panic, and makes both end the VMM, so the service sees an exit and the next command boots a fresh guest. `panic=-1` is already on T1's kernel command line; T2 settles what CH does with the reset that follows. A panicked guest must not spin a vCPU: under D3 there is no per-VM CPU quota to stop it. Until CH has `--guest-reset-action=exit-vmm` (the CH bump checklist), the launcher kills the VMM at CH's rebooting event (from `--event-monitor` on an fd: VMM-authored, bounded, never logged). That race was won in about ten tries; it is not a guarantee.

**Rows:**
1. `exec_streams_and_returns_the_exit_code`: two stdout pieces arrive before `Exit(3)`; stdin is echoed. Mutation: buffer stdout to the end.
2. `agent_execs_are_10001_without_capabilities_and_root_execs_are_0`: agent execs have no supplementary groups; root execs start in `/`. Mutations: drop `setpriv`; `--init-groups`.
3. `a_guest_process_cannot_reach_the_agent`: first a control listener on `(ANY, 1700)` proves loopback connects; then, as 10001 and as root, connects to `(1, 600)` and to the guest's own CID are closed and the request's marker is absent. Without loopback it is a recorded skip, backed by CI `AcceptFilterTests`. Mutation: remove the peer check.
4. `only_guest_root_can_bind_the_agent_port`: 10001 gets `EACCES`. Mutation: port 1600.
5. CI: `the_host_drops_a_hostile_peer`: a 65 KiB guest frame, an unknown type, a 33-byte `OK` line and a peer that never answers each end `Lost` within the deadline, with the connection closed and memory bounded. Mutation: no guest-side length check.
6. `a_32000_byte_command_runs`. Mutation: a 4 KiB `Exec` limit.
7. `the_agent_and_the_forwarder_survive_kill_all`: after `kill -9 -1` as 10001, the next exec runs and port 3128 is still held by uid 10002. Mutation: run the forwarder as 10001.
8. `a_memory_hog_leaves_the_agent_answering`: a `sudo` hog in a person VM. Mutation: no `memory.max` on `work`.
9. `agent_death_powers_the_vm_off`: root kills the agent and the VMM exits within 5 s. Mutation: `exec` the agent from `guest-init`.
10. `the_spawn_heads_come_from_the_lower`: root plants `/usr/local/bin/{sh,setpriv,setsid}` that write a marker, a loader at the merged root's `PT_INTERP` path, an `/etc/ld.so.preload` and a `libnss_files` that write markers too; every marker stays absent (0). Mutations: spawn `sh` by name; start the heads without the lower's loader; no `ld.so.preload` mask.
11. `a_guest_reboot_or_panic_ends_the_vmm`: root runs `reboot -f`, then (a second boot) `echo c > /proc/sysrq-trigger`; each time the VMM exits within 5 s and the next exec boots a fresh guest. Mutation: drop the kernel argument T2 chose.
12. `the_runtime_image_is_unchanged_and_the_pause_process_is_podman`: the runtime image's build context and Dockerfile equal T1's, the container suite's `MachineProfileTests.a_woken_machine_runs_a_nested_image` stays green, and in a guest the pause process is `podman`. Mutations: catatonit in the runtime image; catatonit at `/usr/bin/catatonit` in the guest image.
13. `a_client_without_the_secret_cannot_drive_the_agent`: a host-side client that connects first with a wrong secret never binds, and the launcher's `Hello` after it does; after that, `Exec` with no `Auth`, with a wrong secret, and a second `Hello` are each closed with their markers absent. Mutations: bind the first `Hello`; no `Auth` check.
14. `a_taken_over_agent_is_killed`: a test client reads `host/boot-secret` before the launcher and binds first; the launcher gets `AlreadyBound`, the VMM exits within 5 s and `StartAsync` throws `GuestTakenOverException`. Mutation: ignore `AlreadyBound`.
15. CI: `the_spawn_is_pinned` (replacing T1's `the_unit_properties_are_pinned`): absolute heads, umask 077, `oom_score_adj` 500, nice 10, an empty environment, no `--api-socket`, the boot-secret disk `readonly=on` from `host/`, one path map. Mutations: spawn `cloud-hypervisor` by name; inherit the environment; the secret disk read-write.
16. `the_secret_reaches_only_the_agent`: 10001 cannot open the secret device, and its node is gone once `guest-init` has read it; `host/boot-secret` is gone after the launcher's `Hello`; the 32 bytes appear in no argv, kernel command line or `/proc/*/environ` of the VMM or of any guest process (a scan as root in the guest and of the VMM's `/proc`). Mutations: keep the file; pass the secret in the agent's argv.
17. CI: `exec_requests_refuse_loader_variables_and_relative_heads`: `LD_PRELOAD`, `LD_LIBRARY_PATH`, `GCONV_PATH`, `LOCPATH`, `BASH_ENV`, `ENV` and a relative `argv[0]` are refused. Mutation: allow `LD_*`.
18. `the_agent_keeps_answering_under_a_connection_flood_and_accept_errors`: 1000 unauthenticated connections held open, then the agent's fd limit lowered as guest root (`prlimit`) to force `EMFILE`; once they close, an authenticated exec runs. Mutations: end the listener on an accept error; no thread-pool minimum (or epoll).
19. `the_forwarder_is_restarted`: root kills the forwarder; within 1 s port 3128 is held by uid 10002 again. Mutation: no restart.

**Owner sees:** the PR body. Commit `feat(sandbox): the guest agent and its vsock protocol`.

## Phase B: the seam (no behaviour change)

### T3 [Opus]: the regression net

**Files:** Create `tests/Meshstead.Sandbox.Tests/Seal/{RecordingDockerClient.cs,ClientCallGoldenTests.cs,Golden/*.txt}`, and `tests/Shared/SandboxContract/{ContractFixture.cs,ExecContract.cs,FileContract.cs,LimitContract.cs,CheckpointContract.cs}` with the Podman fixture.

**Behaviour:** §1's proof, on unmodified `origin/dev`.
- Golden scenarios: the first command in `p-`; an `image missing` first command (no volume and no socket left behind); idle sleep; wake; a checkpoint then a restore of a kept machine; delete; heal; a start pass with a running kept, a mismatched and a `created`-only container; an `s-` run and its sweep.
- Contract rows: exit code, stdout/stderr, stdin, a 32,000-byte command, the output cap, streamed pieces, a timeout ending a TERM-ignoring child, abandon ending the command, `OutOfMemory` on 2.5 GB in 2 GB, file write/read/list, zip, export, usage, fingerprint, and checkpoint create/restore/before-undo/keep N/delete.
- The PR body records every suite's counts.

**Rows:** one per golden. Mutations: start before the image-id inspect → `first_command` red; restore removes instead of stopping → `restore` red; skip one stats call → `wake` red. The contract rows are their own proof on containers.

**Owner sees:** nothing changes. Commit `test(sandbox): call goldens and a contract suite for the container backend`.

### T4a [Opus, deep]: extract `PodmanBackend`

**Files:**
- Create: `src/Meshstead.Sandbox/Containers/{PodmanBackend.cs,ContainersDoctor.cs}` (namespace `Meshstead.Sandbox.Containers`); the rest of the seam in `src/Meshstead.Sandbox.Abstractions/`; `src/Meshstead.Sandbox/WorkspaceMachines.cs` (the neutral half of `WorkspaceContainers`); `tests/Meshstead.Sandbox.Tests/Machines/{MachineDecisionTests.cs,RecordingBackend.cs}`
- Modify: `WorkspaceContainers.cs` (a thin shim that keeps today's name and members and delegates, so no test changes), `PodmanSandboxRunner.cs` (lifecycle calls through the seam), `SandboxHost.cs`

**Behaviour:** a pure extraction of lifecycle, look/difference, create (with `beforeMachine`), start, stop, remove, list, sweep, idle, pids and disk. Exec, checkpoints and the egress placement stay where they are.

**Rows:**
1. The T3 goldens and contract are unchanged, with zero test edits. Mutation: any reorder in `PodmanBackend`.
2. `MachineDecisionTests` (one theory):
   - differing + busy → no call, and the error;
   - kept + stopped + matching → `StartAsync`;
   - a failed start → one `RemoveAsync` and one `CreateAsync`, and a second failure is the error;
   - `Reserve` before `CreateAsync`, `Release` on its throw;
   - a throw from `CreateAsync` with the machine still running is a contract breach the fake reports;
   - the idle pass skips a held key;
   - a stop that is not confirmed keeps the socket.
   Mutation: remove each guard in turn.

**Owner sees:** nothing changes. Commit `refactor(sandbox): the container lifecycle behind IMachineBackend`.

### Carry-forward from the T3 and T4a reviews (binding on T4b to T6)

- **T4a landed with the seam types (`Machines.cs`, namespace `Meshstead.Sandbox.Abstractions`) compiled into the host**, because `Meshstead.Web.Tests.LayoutTests.modules_reference_only_what_they_may` pins the host's references. T5 must MOVE the file (not copy: MicroVm.Tests references both assemblies), add the host's reference to Abstractions, update that layout row and add the two `COPY` lines to `deploy/sandbox.Dockerfile`.
- **T4b:** the new `BackendLayoutTests` rule will hit the two shims (`WorkspaceContainers.cs`, the runner shim): name them as temporary exceptions T4c removes. `SealFlags` statics and the container-worded log texts stay in `WorkspaceMachines` (changing the texts is a behaviour change). `IWorkspaceStore` grows to the plan's shape.
- **T4c:** specific sed rules go BEFORE the general rename: the seal pin becomes `"PodmanBackend.cs: seal.Profile.CreateContainerAsync("`, and `WorkspaceContainers.ImageChanged` (in `Seal/SystemPathsTests.cs`) becomes `PodmanBackend.ImageChanged`. `StalledEngineTests` (4 places) and `WorkspaceLifecycleTests` (2) advance fake time by `WorkspaceContainers.RemoveTimeout` to fire `PodmanBackend`'s bound: keep the two 10 s constants equal or point those tests at `PodmanBackend.RemoveTimeout`. Seal `WorkspaceMachines` again once the shim is gone.
- **T6 (VM backend must meet the contract strictly):** Create/Start throw only once the machine is confirmed not running (kill the VMM and wait for the reaped child first). Today's container backend has a known gap (create fails, bounded removal times out, the socket made before the create stays open, the next command finds the container running with no memory reserved); the host should also hold memory for a running machine it finds unreserved, as its own small change (not in a refactor). A VM that has booted before and has no VMM running reports `Stopped`, never `Created` (otherwise the start pass removes it and its layer: after a service restart every kept VM arrives that way). `ListAsync` reports running machines with their key. Leftovers are handled one way only (`IsMachine=false` in the list, or `SweepLeftoversAsync`). `DifferenceAsync` takes only the backend's own inspected looks. VM decision rows pin socket-before-start and socket-before-create via `RecordingBackend`, and use `RecordingBackend.Audit`.

### T4b [Opus, deep]: exec, checkpoints and egress through the seam

**Files:**
- Create: `Containers/{PodmanPendingExec.cs,ContainerWorkspaceStore.cs,ContainerEgressPlacement.cs}`, `SandboxRunner.cs` (the neutral half of `PodmanSandboxRunner`)
- Modify: `Checkpoints.cs` (over `IWorkspaceStore`), `Egress/EgressSockets.cs` (over `IEgressPlacement`), `PodmanSandboxRunner.cs` (a shim), `SealFlags.cs` (policy into `MachineProfile`)

**Behaviour:** a pure extraction; the two exec phases and their tokens are kept exactly (§1); the wrapper reads `MemoryEventsPath`.

**Rows:**
1. As T4a row 1.
2. `BackendLayoutTests`: no type outside `Meshstead.Sandbox.Containers` and the registration uses `Docker.DotNet`. Mutation: move one Docker call into `SandboxRunner`.

**Owner sees:** nothing changes. Commit `refactor(sandbox): exec, undo and egress through the backend seam`.

### T4c [Sonnet, Opus review]: the renames

**Files:** Create `tests/rename-map.sed` (committed). Delete the two shims; rename in tests by the script only.

**Rows:**
1. `sed -f tests/rename-map.sed` over `origin/dev`'s tests equals HEAD's tests byte for byte, except the named fixture files; counts are equal.
2. The goldens are unchanged.

**Owner sees:** nothing changes. Commit `refactor(sandbox): SandboxRunner and WorkspaceMachines by name`.

### T5 [Sonnet, Opus review]: projects

**Files:**
- Move: `Containers/` to `src/Meshstead.Sandbox.Containers/` with the seccomp resources; the Abstractions code to its own project; the Podman-backed tests to `tests/Meshstead.Sandbox.Containers.Tests/` (`Seal/` with the goldens, `PodmanFixture.cs`, `SyscallProbe.cs`, `SealLayoutTests.cs`, `SeccompProfileTests.cs`, `ImageTagTests.cs`, `ScratchTests.cs`)
- Modify: `Meshstead.slnx`, the csprojs (§2), `deploy/sandbox.Dockerfile`, `README.md` (test commands)

**Rows:**
1. The counts from T3's PR, equal, split across the projects.
2. `BackendLayoutTests` assembly rules (§2). Mutation: a `Docker.DotNet` reference in MicroVm.
3. `the_sandbox_dockerfile_copies_every_referenced_project`. Mutation: delete one COPY.

**Owner sees:** nothing changes. Commit `refactor(sandbox): container and microVM backends in their own projects`.

## Phase C: the thin slice, behind `Sandbox:Backend=microvm`

### T6 [Opus, deep]: the microVM backend

> **Split (decided 2026-11-20, after Phase B merged as T3 to T5, dev ef91043):** T6 is two PRs, each with its own deep review. **T6-1** = the backend core, run as the test account (`meshstead-vmtest`): `MicroVmBackend`, `RootImage`, `VmEgressPlacement`, `VmPendingExec`, `KvmProbe`, `ContainerBounds`, the VMM lifecycle with bounded kill/`Stuck`/crash handling, host root execs only from the lower, the registration (`Sandbox:Backend=microvm`), `PR_SET_DUMPABLE` 0 in `Main`, rows 1-11, 15, 18, 19. **T6-2** = the service in its own image: `compose.microvm.yaml`, `ServiceShapeFixture`/`ServiceImageSmokeTests`, PID 1 / `init: false`, rows 12, 13, 14, `sock/` symlink hardening (16) and the takeover quarantine (17). T6-1 is merged behind the setting but is NOT to be enabled anywhere until T6-2 is merged (the PR says so, and the status warning says "preview"). The VM runner is a second concrete runner in the host (`MicroVmSandboxRunner : SandboxRunner`, same shape as `ContainerSandboxRunner`, a second named exception in `BackendLayoutTests.Registration`); a backend factory stays deferred unless it removes duplication without test edits.

**Files:**
- Create: `src/Meshstead.Sandbox.MicroVm/{MicroVmBackend.cs,MachineState.cs,RootImage.cs,VmEgressPlacement.cs,VmPendingExec.cs,KvmProbe.cs,ContainerBounds.cs}` (the probe and the cgroup reader the backend checks at start; T8's doctor reuses both), `deploy/compose.microvm.yaml` (§6), `tests/Meshstead.Sandbox.MicroVm.Tests/ServiceShapeFixture.cs`
- Modify: `MachineFolders.cs`, `src/Meshstead.Sandbox/Egress/EgressSockets.cs` (`vm` known), `src/Meshstead.Sandbox.Abstractions/SandboxSettings.cs`, `src/Meshstead.Sandbox/BackendRegistration.cs` (`Endpoint` not required for `microvm`), `src/Meshstead.Sandbox/Program.cs` (`PR_SET_DUMPABLE` 0 as the first statement of `Main`; an exit code, not an abort, on a failed start), `deploy/sandbox.Dockerfile` (`e2fsprogs` only, for `CreateSparseExt4`; no systemd), `deploy/vm/guest-init`, `README.md` (`--project-directory deploy` in every command, §6)
- Test: `tests/Meshstead.Sandbox.MicroVm.Tests/{VmLifecycleTests.cs,VmFixture.cs,ServiceImageSmokeTests.cs}`

**Interfaces:**
- `MicroVmBackend : IMachineBackend`, with `Name` = `microvm` and `ReserveBytes` = `(MemoryMb + 256) MiB`.
- `DifferenceAsync` names `root image` or `profile` (never `containers`).
- Checkpoints return `CheckpointState.Failed` until T10, and the status warns `microVM preview: no network and no undo yet.`

**Behaviour:** §3 and §5. `LookAsync` opens `host/key` and refuses a key that differs (`id16` is a hash).

**The VMM lifecycle (D3): child-process supervision on T2's `VmmProcess`, no systemd.**
- **Spawn:** T2's launcher, under the key lock; the boot's secret stays in the machine's table entry. `GuestTakenOverException` is a compromise: the takeover quarantine (§5), never an automatic reboot of that key.
- **Stop and start:** stop = `guest-sleep`, then `SIGKILL` after 5 s, confirmed by the reap; start = a fresh spawn after the stale `v` is unlinked. Never two children for one key. Every exit has a cause (`Requested`, `Exited`, `Killed`), so a requested stop is not logged as an unasked exit. `KillAsync` and `DisposeAsync` are bounded: a VMM that does not reap (a D-state process) is marked `Stuck`, keeps its reservation, is logged, and its key gets no second child.
- **Host root execs come only from the lower**, `guest-sleep` and `guest-busy` included, as `<lower loader> <lower bash> <script>` with cwd `/`. The group killer kills the command's own process group or `work`'s `cgroup.kill`, never `kill -1` (which, as root, would take the agent, the forwarder and init).
- **Crash handling:** a child that exits unasked is reaped, logged in one line (exit code or signal), its command in flight ends `Lost`, and the next command boots it. A service exit takes every child with it (§5); the start pass has nothing to adopt.
- **The service** sets `PR_SET_DUMPABLE` 0 as the first statement of `Main`, before any child and before the probe boot, so a VMM, which has its uid, cannot read its memory or `/proc/<pid>/environ`. Under the override it is PID 1 (`init: false`, §3), if row 14 passes.
- **At start** the backend runs `KvmProbe` and `ContainerBounds` and refuses with their sentences (§6 checks 2-4), so rows 7 and 12 need no doctor.
- **`sock/` is VMM-writable** (CH's landlock gives it `w` on the vsock socket's folder), so every open, bind, connect and unlink the service makes inside `sock/` refuses to follow a symlink (`O_NOFOLLOW`, or an `lstat` that must show a socket before an unlink). `connect(2)` follows symlinks and takes no flag, so the service connects through a directory fd opened with `O_NOFOLLOW` (`/proc/self/fd/<dirfd>/v`) after an `lstat` shows a socket; a symlink found there quarantines that machine (§5).

**Rows:**
1. `a_command_runs_in_its_own_kernel`: `uname -r` differs from the host's, and `/workspace` is `vdb`. Mutation: the workspace on tmpfs.
2. `a_sleeping_machine_keeps_its_files_and_installs`: a one-file `.deb` installed by `sudo dpkg -i` and `/workspace/a`; after a sleep both are there, with the same `created`. Mutation: a tmpfs layer.
3. `an_image_upgrade_then_a_restart_keeps_the_workspace_and_its_undo_points`: write a file and plant a checkpoint file in `host/checkpoints/`; install a new `root.img`; the idle pass replaces the sleeping machine; a second host runs its start pass; the file and the checkpoint are still there. Mutation: the start pass removes folders without `machine.json`.
4. `two_commands_into_a_sleeping_machine_boot_it_once`: one spawn (one VMM pid). Mutation: boot outside the key lock.
5. `a_machine_whose_vmm_exits_before_hello_is_replaced_once`: root whites out the agent in the layer. Mutation: no heal.
6. `a_slow_hello_keeps_the_layer`: a `RunnerDelays` hold past 5 s with the VMM alive; the command fails with its error, and the next command finds the same `layer.img` inode. Mutation: heal on timeout.
7. `bounds_hold_and_privilege_is_none`: inside the guest, `MemoryMb` of RAM and `Cpus` vCPUs; from the VMM's `/proc/<pid>/status`, `CapEff 0`, `NoNewPrivs 1`, `Seccomp 2`, the `kvm` group; its nice is 10, its `oom_score_adj` 500 and its environment empty; folders and sockets 0700 (umask 077). Mutations: inherit the service's environment; `ContainerBounds` stubbed to `memory.max` = `max` → the backend refuses at start.
8. `a_vmm_killed_under_a_command_is_lost_logged_and_the_next_boots`: the log has the exit signal and no guest text. Mutation: treat an exited child as running.
9. `a_service_restart_ends_every_vm_and_the_next_boot_is_clean` and `a_stale_v_socket_is_replaced`: a host stopped with a guest writing and syncing leaves no VMM; a second host's first command boots it, and the guest's `fsck -n` is clean with every synced file present. Mutation: no unlink of a stale `v`.
10. `delete_removes_the_workspace_layer_and_undo_points` and `a_scratch_machine_leaves_nothing`. Mutations: leave `layer.img`; skip the scratch sweep.
11. `a_foreign_key_file_is_refused`. Mutation: no `host/key` check.
12. `the_service_in_its_own_image_runs_one_command_in_a_vm` (`ServiceImageSmokeTests`): as T1's option-B check (row 10), with the real service image and `compose.microvm.yaml` (`/dev/kvm`, `group_add`, the caps, `cap_drop: ALL`, read-only, Docker's seccomp and AppArmor), one `run_command` through the API; then a hog VM leaves the container with no OOM kill outside its guest, and a container stop leaves no VMM and clean disks. Idle CPU with the agent and the forwarder is re-measured and recorded. Mutation: drop `group_add` → the backend's start-time `KvmProbe` refuses with check 2's sentence, not a hang.
13. `a_child_cannot_read_the_service_or_pid_1`: a probe child spawned by the service as a VMM would be, but **without landlock** (so the row tests dumpable and PID 1, not landlock), reads `/proc/<service pid>/environ`, `/proc/<service pid>/mem` and `/proc/1/environ`; all three are refused. It runs before the doctor's probe boot would. Mutations: no `PR_SET_DUMPABLE` 0; `init: true` in the override (then `/proc/1/environ` is readable and the row is red).
14. `a_failed_start_as_pid_1_exits`: with `init: false` and an unreadable `VmDirectory`, the service exits non-zero within 10 s and compose restarts it; it does not spin. Mutation: abort on that path. **If this row cannot pass,** `init: true` stays, row 13 drops its `/proc/1` read, and the PR records that the tokens are readable from `/proc/1/environ` and whether CH's landlock rules reach `/proc`.
15. CI: `the_root_and_kernel_paths_sit_under_the_read_only_folder`: the argv's `--kernel`, its root `--disk` and the VMM binary are under `<VmDirectory>/shared/`, and the override binds that folder read-only. Mutations: `root.img` at `<VmDirectory>/root.img`; `read_only: false` in the override.
16. `a_symlink_in_sock_is_not_followed`: a planted `sock/v_3128` symlink to a file outside `sock/`, and a stale `v` that is a symlink; the service neither binds, connects through nor unlinks the target, the file is unchanged, and the machine is quarantined. Mutation: a plain unlink, bind and connect without the checks.
17. `a_taken_over_guest_is_quarantined`: a stubbed `GuestTakenOverException`; `layer.img` is gone, `host/compromised` exists, the next command gets the sentence and spawns nothing, the log has one loud line and the doctor's warning names the key; removing `host/compromised` lets it boot with a fresh layer. Mutation: reboot automatically.
18. `a_stuck_vmm_is_bounded_and_a_requested_stop_is_not_a_crash`: with a fake child whose reap never completes, `KillAsync` and `DisposeAsync` return within their bound, the machine is `Stuck` with its reservation kept, and no second child is spawned for the key; a requested stop logs `Requested`. Mutations: an unbounded wait; no cause.
19. `host_scripts_run_from_the_lower_and_the_killer_spares_the_agent`: a planted `/usr/bin/bash` and `fstrim` in the layer do not run during `guest-sleep` and `guest-busy`; a timed-out command's group kill leaves the agent and the forwarder alive. Mutations: run `guest-sleep` by path in the merged root; `kill -1` as the killer.

**Owner sees:** with `MESHSTEAD_SANDBOX_BACKEND=microvm` on a test deploy (after `setup.sh`'s `.env` lines and the override), an agent's `uname -r` shows the guest kernel; files and the terminal work; Admin → Sandbox shows the preview warning. Commit `feat(sandbox): a microVM machine per workspace, behind a setting`.

### T6a [Opus]: discard in the service's container (the measurement for D5)

**Files:** Create `tests/deploy/discard-check.sh`; no product change. The results go in the PR body.

**Behaviour:** in `ServiceShapeFixture` (Docker's default seccomp, `io_uring` refused), measure:
- which disk backends cloud-hypervisor v54.1 offers without `io_uring`, and whether any turns a guest discard into `fallocate(PUNCH_HOLE)` (which Docker's default seccomp allows); the same for the newest CH release;
- whether `fallocate --dig-holes` on a sleeping image reclaims anything after a write-and-delete cycle (expected: almost nothing; unverified);
- the growth of a workspace image under a scripted write-and-delete workload, against `WorkspaceDiskGb`, and the size of an undo point and a backup copy taken after it.

**Rows:** the measurements, recorded; a control that the same workload outside the container (`io_uring` available) gives space back after `fstrim`, so the run can tell the two apart.

**Owner sees:** the numbers and D5's recommendation; D5 is decided before T10 starts. Commit `test(sandbox): discard in the service's container, measured`.

### T7 [Opus]: the contract suite on microVMs

**Files:** Wire `tests/Shared/SandboxContract/` into `Meshstead.Sandbox.MicroVm.Tests`, and fix in the VM backend whatever goes red. The suite runs twice: as the test account, and in `ServiceShapeFixture`.

**Rows:** T3's contract rows (the checkpoint rows after T10). Mutations on the VM side:
- `MemoryEventsPath` pointed at a file that never moves for the command (a missing file, or `infra`'s `memory.events`) → the OOM row red. (T3 found that `/proc/vmstat` cannot do this on either backend: a kill inside the machine also raises the kernel-wide `oom_kill`. T3's row `a_memory_kill_in_another_workspace_does_not_make_a_command_out_of_memory` pins the containers side; on microVMs add a VM-only row: an OOM kill in the guest outside `work` while a command ends 137 by its own hand must end `Exited`.)
- Room and scratch theories run on VMs before T12's room profile exists: mark them skipped-with-reason until T12, not green;
- ignore `StdinEnd` → the stdin row red;
- the killer as `Agent` in a person VM where the child ran `sudo` → the timeout row red;
- the guest output cap not applied → the cap row red.

`git commit` and `npm install` timings on both backends are recorded (the slower fsync), and once more for microVMs in the service's container (T6 row 12's shape), where Docker's seccomp refuses `io_uring_setup` and CH uses its fallback disk backend.

**Owner sees:** nothing new. Commit `test(sandbox): the contract suite on microVMs`.

### T8 [Opus, deep; the UI part Sonnet]: the doctor, the choice, setup

**Files:**
- Create: `src/Meshstead.Sandbox.MicroVm/MicroVmDoctor.cs`, `src/Meshstead.Sandbox/{BackendSelection.cs,MigrationMarker.cs}`, `deploy/vm/setup.sh`, `deploy/build-runtime.sh` (the runtime image; then, where `vm/` exists, the VM-only guest image and `build-root.sh` from it)
- Modify: `src/Meshstead.SandboxProtocol/SandboxContracts.cs` (`Isolation`, `Machines`, `Current` = 4), `BackendRegistration.cs` (under the override only the VM backend is constructed: no engine), `src/Meshstead.Web/Admin/AdminSandbox.cs`, `web/src/features/admin/pages/SandboxPage.vue`, `README.md` (step 4 = `build-runtime.sh`, which builds the VM-only image only where `vm/` exists, so a container-only install's step is today's; an optional "microVMs" step = `setup.sh`; the service's reach; under microVM the machines share the sandbox service's memory and CPU caps, and a restart of the service ends every running machine)
- Test: `MicroVmDoctorTests.cs`, `BackendSelectionTests.cs`, `AdminSandboxTests.cs`, `web/tests/SandboxPage.spec.ts`, `WireSurfaceTests`

**Behaviour:** §6, including the selection rules, which hold from here on (Global Constraints).

**Rows:**
1. One theory row per check: a 0755 folder, a long path, a `kvm` gid the service was not given, a `/dev/kvm` that does not open or answers a wrong API version, a container with no fitting memory cap (`memory.max` = `max`, below `TotalMemoryMb + 512` MiB, or `TotalMemoryMb` 0), a wrong checksum, an old `guestProtocol`, a reachable `/run/podman` socket, a missing marker. `auto` → containers with that sentence; `microvm` → the start fails with it. Mutation: reorder the probe boot before check 3.
2. `with_the_marker_auto_refuses_instead_of_falling_back`, `without_the_override_under_the_marker_it_refuses` and `containers_under_the_override_is_refused`. Mutation: fall back.
3. `a_hanging_probe_is_bounded`: a stub CH that sleeps forever; the check is done within 15 s, and the child is killed and reaped. Mutation: no kill timer.
   Also `the_probe_has_no_serial_and_checks_the_protocol`: the probe's argv has `--serial off --console off`, its marker is its `Hello`, and a `Hello` protocol that differs from `root.json`'s `guestProtocol` fails check 7. Mutations: a serial console for the probe; skip the protocol compare.
4. `setup_stops_the_workspace_containers_before_the_override` (F26, the test host): a running workspace container is stopped before `vm/migrated` is written; under the override the service makes no engine call at start. Mutation: skip the stop.
5. `the_status_names_isolation_and_machines`, and the page lines. Mutation: drop the fields.
6. `all_checks_pass_on_a_kvm_host`: in the service image with the override (T6 row 12's shape), through `remote-test-vm.sh`.
7. `setup.sh`: `shellcheck`; a second run leaves `.env` as the first left it unless the `kvm` gid changed; a `/dev/kvm` of group 0 is refused with its sentence; the owner runs it twice on the test host, with both outputs in the PR.
8. `the_service_under_the_override_has_no_engine_socket` (`ServiceShapeFixture`): `/run/podman` is the empty read-only mount, no `podman.sock` exists, and a connect to the base file's socket path fails. Mutation: drop the shadow from the override → red (seen red, listed in the PR).

**Owner sees:** Admin → Sandbox shows `Isolation: containers (shared kernel)` and why, plus the machines line; after `setup.sh` on the test host it says microVMs are available; with the setting, `Isolation: microVM`. Commit `feat(sandbox): the doctor picks the backend and says why`.

## Phase D: parity

### T9 [Opus, deep]: egress over hybrid vsock

**Files:** Modify `VmEgressPlacement.cs`, `MicroVmBackend.cs`, `deploy/egress-forwarder.py`, `src/Meshstead.GuestAgent/Forwarder.cs`. Test: `VmEgressTests.cs`, and `ForwarderTests` (a unit row for the option).

**Behaviour:** the forwarder is Python, and a `python3` started by path comes from the merged root. So the agent binds `127.0.0.1:3128` once and hands the forwarder that pre-bound listening fd at every (re)start, so a restart leaves no window in which 10001 can take the port; and it starts the forwarder through the lower's loader and the lower's `python3` (no `PYTHON*` variables). If that cannot be made to hold, the fallback is the forwarding loop inside the agent (`Forwarder.cs`), at the cost of F11's separate uid.

**Rows:**
1. `a_proxied_request_reaches_the_core_with_the_machines_key`. Mutation: take the key from the request.
2. `one_machine_cannot_use_anothers_socket`: two VMs, each preamble with its own key. Mutation: one shared listener.
3. `sleep_closes_the_socket_and_keeps_workspace_img`. Mutation: the placement owns the key folder.
4. `a_refused_host_is_a_403_with_the_sentence`.
5. `apt_pip_and_npm_go_through_the_proxy` (network-gated). Mutation: no `MESHSTEAD_EGRESS_VSOCK`.
6. `a_woken_machine_has_a_new_socket`. Mutation: no `EnsureAsync` at wake.
7. `the_forwarder_restart_leaves_no_port_squat_window`: 10001 tries to bind `127.0.0.1:3128` in a loop while root kills the forwarder 20 times; every bind fails, and egress works after each restart. Mutation: the forwarder binds the port itself.
8. `the_forwarder_runs_from_the_lower`: a planted `python3` in the layer that writes a marker is not run. Mutation: start `python3` by path.

**Owner sees:** in a microVM chat, a `curl` raises the usual card and the Network line. Commit `feat(sandbox): workspace network for microVMs over vsock`.

### T10 [Opus, deep]: undo for microVMs

**Files:** Create `src/Meshstead.Sandbox.MicroVm/VmWorkspaceStore.cs`; modify `MicroVmBackend.cs`. Test: `VmCheckpointTests.cs`, and the contract's checkpoint rows on VM.

**Behaviour:** §5's frozen copy and undo, with the free-space floor; `FrozenCopy` (new, in `VmWorkspaceStore.cs`) is the one primitive T13's daily copy reuses. Starts only after D5 is decided.

**Rows:**
1. `a_checkpoint_taken_while_a_command_writes_restores_cleanly`: a file written and synced before the freeze; restore; boot the restored image; the file is there and the guest's `fsck -n` is clean. Mutation: skip the freeze.
2. `a_failed_freeze_copies_nothing`. Mutation: copy anyway.
3. `a_failed_thaw_never_leaves_the_machine_frozen`: the VMM is killed and the next command runs. Mutation: no kill.
4. `restore_survives_a_crash_at_every_step`: kill the service after the copy, after the fsync, after the link and after the rename; a `workspace.img` always exists and is either the old or the new one; the next start sweeps `.partial`. Mutation: rename away first.
5. `a_missing_image_beside_undo_points_is_an_error_not_an_empty_disk`. Mutation: create when missing.
6. `an_unmountable_workspace_says_so_and_keeps_the_layer`: zero `vdb`'s superblock in a test image. Mutation: heal on it.
7. `sleep_on_a_frozen_filesystem_ends_in_5_s`. Mutation: no kill.
8. `below_the_floor_no_undo_point_is_taken` (a fake free-space reader). Mutation: no floor.
9. `a_failed_or_timed_out_copy_thaws`: the copy fails (a full test disk), then, separately, outlasts its bound (a `RunnerDelays` hold); both times the guest is thawed (a write succeeds right after) and no `.partial` remains. Mutation: thaw only after a successful copy.
10. `a_command_during_a_frozen_copy_waits_and_never_heals`: a `RunnerDelays` hold keeps the copy running; a command arriving meanwhile waits and runs after the thaw, and one with a shorter budget ends `NotStarted`; `layer.img` keeps its inode, and the log has no `Unanswered` and no `RemoveIfAlone`. Mutation: copy outside the key lock.

**Owner sees:** undo works in a microVM chat. Commit `feat(sandbox): undo for microVM workspaces`.

### T11 [Opus, deep]: sleep, wake and memory

**Files:** Modify `MicroVmBackend.cs` (`OnlyInfrastructureAsync` via `guest-busy`, which, like `guest-sleep`, runs through the lower as T6 set out, `OutOfProcessIdsAsync` via `work`'s `pids.current`, `DiskBytesAsync` = the allocated bytes of `layer.img` plus `host/checkpoints/`), `deploy/vm/{guest-sleep,guest-busy}`. Test: `VmSleepTests.cs`.

**Rows:**
1. `an_idle_machine_sleeps_and_a_server_keeps_it_awake_up_to_a_day` (`ManualTimeProvider`; a `sudo`-started server counts too). Mutation: count only uid 10001.
2. `a_lone_pause_process_lets_it_sleep`, with the pause process under the name T2 left it (`podman`; `catatonit -P` if Podman finds a catatonit). Mutation: count `podman`.
3. `the_memory_sum_refuses_with_the_sentence`, with the overhead included. Mutation: reserve `MemoryMb` only.
4. `a_kept_awake_machine_gives_memory_back`: VMM RSS after the cache drop is below 60 % of its peak (recorded). Mutation: no cache drop.
5. `sleep_trims_the_disks`. Mutation: no `fstrim`. **It cannot pass in the service's container until D5 is decided** (discards are dropped there); until then its in-container run is an expected failure naming D5, and the row as the test account must pass.

**Owner sees:** the same sleep and wake as containers, and the machines line moves. Commit `feat(sandbox): microVMs sleep, wake and give memory back`.

### T12 [Opus, deep]: rooms and nested containers in a guest

**Files:**
- Modify: `deploy/vm/guest-init` (the §3 profiles), `MicroVmBackend.cs`, `src/Meshstead.Sandbox.Abstractions/MachineProfile.cs`, `src/Meshstead.Agent/Turns/PlatformPrompt.cs`, `src/Meshstead.Web/Admin/{UpdateAgent.cs,AgentView.cs}`
- Modify: `web/src/features/admin/pages/AgentsPage.vue` (D1: ticked and disabled under microVM, with `Always on: this sandbox runs each machine as a microVM.`; `UpdateAgent` keeps the stored flag for the container backend)
- Test: `VmRoomTests.cs`, `VmNestedTests.cs`, `PlatformPromptTests.cs`, `web/tests/AgentsPage.spec.ts`

**Rows:**
1. `a_room_machine_never_gives_root`: Task 6's row 2 list inside the guest; `exec sudo` → 126; review-task6 finding 1's chroot/NSS probe against file-capability `newuidmap`. Mutation: no bind over `/usr/bin/sudo`.
2. `a_room_member_cannot_restore_sudo_from_the_layer`: a sudo rule, a `sudo` file and a loader at the lower binaries' `PT_INTERP` path written into the layer; after a sleep and a wake, sudo is still refused and host execs do not run the planted loader (T1: the lower's binaries load their loader from the merged root; T2's answer holds in rooms). Mutation: bind from the merged root.
3. `a_room_agent_writes_only_the_rooms_places` (the Task 6a T1 allow-list, with the loader's folders `/lib64` and `/usr/lib` on the root-owned side). Mutation: chown `/usr/local/bin` to 10001 in the root build.
4. `nested_podman_runs_and_builds_in_person_and_room`. Mutation: NNP on in rooms.
5. `the_sysctls_hold_in_a_room`: `io_uring_setup` is refused for 10001. Mutation: skip the sysctls.
6. The prompt and checkbox texts, exact, for each backend.
7. `a_rooms_merged_root_cannot_hijack_a_host_exec`: the full probe of the merged root in a room, beyond T2's minimum: chroot, NSS (`/etc/nsswitch.conf` and `libnss_*`), locale (`/usr/lib/locale`, `LOCPATH`) and gconv (`/usr/lib/x86_64-linux-gnu/gconv`, `GCONV_PATH`) plants, each with a marker; every host exec in a room leaves every marker absent. Mutation: run one host exec without the lower's loader.

**Owner sees:** a room's microVM behaves as a room machine with containers, and the checkbox reads "Always on" under microVM. Commit `feat(sandbox): rooms and nested containers in microVMs`.

## Phase E: the default

### T13 [Opus, deep]: migration and backups

**Files:** Create `deploy/vm/migrate-workspaces.sh` (called by `setup.sh`) and `src/Meshstead.Sandbox.MicroVm/BackupCopies.cs` (the daily frozen copy); modify `deploy/backup-workspaces.sh`, `SandboxSettings.cs` (`BackupCopyHour`) and `README.md`. Test: `MigrationTests.cs`, `BackupScriptTests.cs` (KVM-gated, using the test account's Podman).

**Behaviour:**
- The sandbox service is stopped first (under D3 that also ends any VM), then the account's running workspace containers (F26).
- For each `meshstead-ws-p-*|r-*` volume without a VM workspace, a rootless `podman run` of the runtime image, with the volume read-only at `/src`, runs `mkfs.ext4 -d /src` into `workspace.img.partial`.
- The host-made image is verified with `debugfs` (entry count and total bytes against the volume) before the rename and before any boot.
- A per-workspace table is printed, and `vm/migrated` (with the count, 0 on a fresh install) is written only when every image verified.
- Volumes stay. Old tar undo points are not migrated.
- The README says plainly that rolling back (`MESHSTEAD_SANDBOX_BACKEND=containers`) shows the files as they were on migration day and loses everything since, and gives the command that deletes the old volumes once you are sure.
- Backups follow §5.
- For O1, measure a real `node_modules` workspace with 10 undo points, and 14 nights of backups; the numbers go in the PR.

**Rows:**
1. `a_migrated_workspace_has_every_file_owner_and_mode`: a 10001 file, a root file, a symlink, a 0600 file and a file with an xattr give an identical listing inside the VM. Mutation: `--owner=0`.
2. `a_failed_verify_renames_nothing_and_writes_no_marker`. Mutation: rename before verifying.
3. `migration_is_idempotent_and_keeps_the_volume`.
4. `the_daily_copy_freezes_a_running_machine_and_thaws_it`: a `RunnerDelays` hold keeps the copy running; a command stalls, then completes; killing the service mid-copy leaves no frozen guest (the VM dies with it) and the next start sweeps the `.partial`. Mutation: thaw only on success.
5. `a_sleeping_machine_cannot_wake_mid_copy`: a command for a sleeping key during its copy waits; the VMM is spawned only after the rename. Mutation: copy outside the key lock.
6. `the_script_archives_only_renamed_copies`: a `.partial` beside a copy is skipped, and the script opens no socket. Mutation: archive `*.img*`.
7. `backups_are_compressed_and_sparse_aware`: an empty 64 GB image backs up in under 1 MB. Mutation: plain `cp`.

**Owner sees:** after `setup.sh` on the test host, every chat's files are in its microVM; the O1 numbers. Commit `feat(sandbox): move workspaces to microVMs, and back them up`.

### T14 [Sonnet, Opus review]: microVM by default (after O1)

**Files:** Modify `README.md` (install: `setup.sh` is the default step on x86_64 KVM hosts; each backend's threat model, plainly; upgrade: nothing changes until `setup.sh`; the doctor line; rollback = drop the override and the marker, D4), `deploy/vm/setup.sh` (the arm64 refusal names the VM suite), `PlatformPrompt.cs` (the Workspace block mentions its own kernel only where true), the release checklist. Test: `BackendSelectionTests.cs`, `PlatformPromptTests.cs`.

**Rows:**
1. `auto_picks_microvm_on_x86_64_when_every_check_passes` (with the override, as from T8; kept as the release's pin). Mutation: keep containers.
2. `setup_refuses_on_arm64`.
3. The exact prompt text for each backend.

**Owner sees:** Admin → Sandbox on the test host says `Isolation: microVM` with no setting. Commit `feat(sandbox): microVMs are the default where KVM works`.

---

## Not in this plan

Snapshot/restore for wake (6.45 s measured); virtiofs; libkrun; Kata; macOS or Windows hosts; multi-host; live migration; GPU; hugepages; nested Podman private networks (they need netfilter); a root helper or per-machine host uids; our own guest kernel (a T1 row 6 failure goes to the owner); a qcow2 chain (pruning needs `qemu-img`; one file copy is the primitive); balloon inflation; disk resize; the CH API socket; per-VM cgroup limits (a delegated cgroup folder bound in from the host, D3); systemd units for VMs; a guest console or debug serial; reverse migration (D4's alternative); new investment in the container backend beyond fixes.

## Risks and burn-down

| Unverified | Settled by |
|---|---|
| The VMM as a direct child of the hardened service container (D3 = B) | T1's option-B check (passed: boot 438 ms, landlock ABI 8 and CH's seccomp under Docker's, vsock both ways, a hog inside the caps, clean disks after a container stop), T6 rows 12-14 |
| Discard under Docker's seccomp: discards are dropped and images only grow (D5) | T6a's measurement, then D5, before T10; T11 row 5 cannot pass in the container until then |
| The engine socket hidden under microVM (without it every wall in §3 is void) | doctor check 5, T8 row 8 |
| Tokens in `/proc/1/environ` under `init: true` | T6 rows 13-14 (service as PID 1, or the plain fallback) |
| Another machine's escapee driving a guest agent | the boot secret, T2 rows 13-16 |
| The rootless pause process named `catatonit -P` once catatonit is in an image | T2 (catatonit only in the VM-only image, outside Podman's path; row 12), T11 row 2 |
| Another machine's escapee winning the agent's first `Hello` | the boot-secret disk, T2 rows 13-16; a takeover quarantines (T6 row 17) |
| A guest reboot that CH restarts in place | the launcher's kill at the rebooting event (a race, T2 row 11) until `--guest-reset-action=exit-vmm` (the CH bump checklist) |
| What CH does on a guest reboot or panic (a panic must not spin a vCPU: there is no per-VM CPU quota) | T2 row 11 |
| Host execs taking their loader from the merged root | T2 row 10, T12 row 2 |
| `mkfs.ext4 -d` keeping `security.capability` | T1 row 1 (`debugfs ea_set` otherwise) |
| Nested Podman in the stock kernel | T1 row 6 (stop and ask), T12 row 4 |
| vsock loopback in the stock kernel | T2 row 3 (control listener) |
| Landlock with a guest → host connect (compatibility only: landlock does not confine connect); a stale `v` | T1 row 8, T6 row 9 |
| Host ENOSPC | T1 row 9 |
| A real agent and node start-up; two VMs; a guest that touches all its RAM; idle CPU | T1 rows 3-5 and 7 and the option-B check (e, f), re-run on the launcher in T2; T6 row 12 |
| Rootless uid mapping of the root build and of migration | T1 row 1, T13 row 1 |
| The slower fsync in sequence | T7 timings; no fix unless a workload regresses |
| Undo and backup disk on ext4 | T13's measurement, O1 |
| Power-cut durability beyond the fsync evidence | not tested; the README says so |

Accepted under D3 (B), not burned down:
- **A shared pool.** One person's VMs compete with another's inside the container's memory and CPU caps. Memory stays fair through admission (`MemoryMb + 256` MiB reserved per VM, the sum below the cap); CPU does not: a VM takes up to its vCPU count, every VM runs at nice 10, and a busy VM can slow another person's. There is no per-VM `CPUQuota`, `TasksMax` or `MemoryMax`. Per-VM caps can return later through a delegated cgroup folder, owned by the account, bound in from the host; not now.
- **A service restart ends every running VM** (an upgrade, a settings change, a crash): commands in flight end, and the next command boots with a journal replay (T1 option-B check (h), T6 row 9).
- **A VMM escape lands inside the service's container,** beside the service and the other machines' files (§3): the walls are landlock, CH's seccomp, Docker's, the read-only mounts, the hidden engine socket, the boot secret and a non-dumpable service (and PID 1, T6 row 14). Not walled: egress requests under another machine's key through its `sock/v_3128`, and signals to the service (denial of service).

**Estimate:** 17 tasks (T1, T2, T3, T4a, T4b, T4c, T5, T6, T6a, T7-T14) against the spike's 16-18. Cut: our own kernel, the balloon policy, the API socket, root versions with a sweep, file operations in the seam, the containers flag in the VM backend. Added: the regression net, the three-step refactor (the owner's layout, the review's proof) and the contract suite.

**Review findings adopted in a different form:** F29's frozen copy of a running machine is adopted as the service's daily frozen copy under the key lock, which the script archives with `tar --sparse -z` rather than `gzip` of the raw image (which would read every hole). F33's override is adopted, with the README's commands moved to `--project-directory`, because `-f deploy/compose.yaml` ignores `COMPOSE_FILE`.
