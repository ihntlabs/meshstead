# Root In Shared Rooms Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A shared room's VM has sudo, as a person's has, so a group can install what it needs; an admin can turn that off for one room, and whoever looks after the room can reset its machine.

**Owner ruling (Jeff, 2026-11-25):** rooms get root, on by default, with a per-room admin switch, the agents told the machine is shared, and a way to reset it. This reverses D2 of `2026-11-19-microvm-sandbox-backend.md` ("No root in a room's VM") and the default of `2026-11-25-room-root.md`, whose sealed room stays as what the switch turns to.

**Architecture:** The guest already has both profiles: a room with root boots `meshstead.profile=person`, a room without boots `room`. The service records which one a kept machine was made with, so a change of the switch replaces it with a fresh layer (`/workspace` stays). The switch lives on `Room` and reaches the sandbox in the header every workspace request already carries. The container backend (frozen) never gives a room root and ignores it.

**Spec:** this file; `docs/superpowers/plans/2026-11-19-microvm-sandbox-backend.md` (profiles); `docs/superpowers/specs/2026-11-23-credential-brokered-git-design.md` ruling 6.

## What the owner accepts

- One member's agent, or a page it was made to obey, can change the system every other member's commands run in, until the machine is reset or replaced. Members already share `/workspace`, `$HOME` and the user, so this makes such a change deeper and harder to see; it does not open a new door between people who share nothing.
- A connected Git provider works in a room only while its owner's command runs (ruling 6, accepted 2026-11-23: any process in that workspace can use it in that window, another member's too). No token is in the VM. Root lets a left-behind process wait for that window more reliably, and read or change what passes through the in-VM proxy. The README says both.
- A member with root can make the room's VM unusable, or have it quarantined; a person could do that to their own.

## Global Constraints

- A person's VM, a scratch VM and the container backend's rooms are unchanged (but for Task 2's two folders in a person's VM).
- A room switched off must never run on a layer a root wrote.
- Header grammar: exactly `^n=([01])(;r=0)?\z`; `;r=0` only for a room whose switch is off, so an older sandbox refuses it (400) instead of giving root, and everything else is byte-for-byte what it is today. No protocol bump.
- A request with no header leaves a machine as it is (its record's), and a room with no machine and no header gets root.
- Only an admin may change the switch; the owner of the room or an admin may reset.
- Tests: what a person would write.

## Review Focus

1. Switched off while commands run, or while the machine sleeps: the next command is on a fresh layer with no root. (Task 1)
2. A process started with sudo in a room still ends at the command's timeout. (Task 1)
3. A sandbox restart between the switch and the next command. (Task 1: the record and the header)
4. A non-admin owner, a member, a person outside the room, a private room: refused. (Task 3)
5. The sandbox is unreachable at a reset: it says so, it does not claim a reset. (Task 3)

---

### Task 1: the sandbox

**Files:**
- Modify: `src/Meshstead.SandboxProtocol/MachineHeader.cs`, `src/Meshstead.Sandbox/{SandboxApi,ISandboxRunner,SandboxRunner,WorkspaceMachines}.cs`, `src/Meshstead.Sandbox.Abstractions/{Machines,MachineProfile}.cs`, `src/Meshstead.Sandbox.MicroVm/{MicroVmBackend,MachineState}.cs`, `src/Meshstead.Sandbox.Containers/*` (call sites only)
- Test: `tests/Meshstead.Sandbox.Tests` (header), `tests/Meshstead.Sandbox.MicroVm.Tests/VmLifecycleTests.cs`

**Interfaces (produces):**
- `public readonly record struct MachineFlags(bool Containers, bool RoomRoot = true)` in the protocol project; `MachineHeader.Format(MachineFlags)`, `MachineHeader.TryParse(string?, out MachineFlags)`. The container label keeps `Format(bool)` and reads only `n=0`/`n=1`.
- `ISandboxRunner.SetMachineFlags(string workspace, MachineFlags? flags)` (was `SetMachineFlag(string, bool?)`; the tests' call sites follow).
- `MachineWant(…, bool Containers, bool Kept, bool Root)`: true for a person, the flag for a room, false for scratch.
- `MachineLook` gains `bool? RoomRoot`: the microVM record's, null elsewhere.
- `IMachineBackend.KillerOf(string key)`: containers, `MachineProfile.KillerOf(key)`; microVM, root in a machine booted with the person profile, else the agent.

Steps:
- [ ] Failing tests. Header: `n=0`, `n=1`, `n=0;r=0` parse; `n=0;r=1`, `n=0;`, `;r=0` do not. KVM: `a_room_has_root_unless_it_is_switched_off`, replacing `a_room_has_no_root_and_a_person_has`: in a room `sudo -n id -u` prints 0, leaves a set-user-id copy of `id` and a line in `/etc/passwd`, and `pip` is not told to require a venv; after `SetMachineFlags(key, new(false, RoomRoot: false))` the next command finds neither, `sudo` refused, `NoNewPrivs: 1`, no capabilities, `nosuid,nodev`, the passwd read-only, the venv required, and `/workspace` kept; the same with the machine asleep at the switch. KVM: a room's command running `sudo sleep 600` that times out leaves no such process.
- [ ] `MicroVmBackend.Spec`: `Root` picks `GuestProfile.Person`; the record's kind is `room-root` for a room with root (so `DifferenceAsync`'s `profile` replaces the machine, and every room machine made before this is replaced once); `MachineProfile.Variables` takes whether the venv is required; `WorkspaceMachines` stores the flags and reads them once a decision, as today.
- [ ] Sandbox and MicroVm suites. Commit.

### Task 2: `pip install` as typed in a VM

Found 2026-11-25 on the live server: in a person's VM `/usr/local/bin` and Python's site folder are root's, so `pip install` as typed cannot work there, though the prompt and the README say it does. The container backend runs `agent-dirs` at each start; nothing does in a VM.

**Files:** `deploy/vm/guest-init`; test in `VmLifecycleTests`.

- [ ] Failing KVM test: in a person's VM and a room's with root, the agent can write `/usr/local/bin` and the purelib folder; in a switched-off room it cannot.
- [ ] `guest-init`, profile `person` only, before the pivot: the lower's `chown -h 10001:10001` of `/mnt/usr/local/bin` and `/mnt/usr/local/lib/python3.*/dist-packages` (the folders only; a failure is ignored). Commit.

### Task 3: the core

**Files:**
- Modify: `src/Meshstead.Core/Rooms/{Room,RoomRecords}.cs`, `src/Meshstead.Tools/Sandbox/{IMachineFlags,MachineHeaderHandler}.cs`, `src/Meshstead.Web/Admin/MartenMachineFlags.cs`, `src/Meshstead.Web/Chat/RoomView.cs`, `src/Meshstead.Agent/Turns/PlatformPrompt.cs`
- Create: `src/Meshstead.Web/Lifecycle/{SetRoomMachineRoot,ResetRoomMachine}.cs`
- Test: `tests/Meshstead.Web.Tests/Admin/MachineFlagWiringTests.cs` (one case), `tests/Meshstead.Web.Tests/Lifecycle/RoomMachineTests.cs`

**Interfaces (produces):**
- `Room.MachineRootOff` (`bool`, default false); `RoomView` gains `MachineRoot`.
- `RoomEventKind` gains, at the end, `MachineRootChanged` and `MachineReset`; `MachineReset` is announced to the room.
- `IMachineFlags.ForKeyAsync` returns `MachineFlags?`.
- `PUT /api/admin/rooms/{roomId}/machine-root` body `{ "on": bool }`: admin policy, shared room of the caller's org that is not being deleted (404 otherwise); stored, audited, `LifecycleNotice.RoomChanged`, and on a change to off one `StopWorkspace` for the room's key in the same commit. 204; no change writes nothing.
- `POST /api/rooms/{roomId}/machine/reset`: the managed-room gate; `ISandboxClient.StopAsync` for the room's key (which removes the machine and keeps `/workspace`), then the audit and the notice. 503 with the sandbox's sentence when it cannot be reached, nothing recorded. 204.

Steps:
- [ ] Failing tests: the header for a switched-off room is `n=0;r=0` and for others unchanged; the PUT: admin 204 and stored, the room's non-admin owner 403, a private room 404; the reset: owner 204 and the sandbox was asked for that key, a plain member 403, sandbox down 503 and no audit.
- [ ] Implement. The prompt's workspace block: a shared room's machine has sudo too unless an admin turned it off there (`sudo -n true` shows); it is shared by everyone in the room, so install what the task needs, and ask before removing or replacing what others may use; where sudo is refused, a venv under `/workspace`. The database sentence follows.
- [ ] Core and Web suites. Commit.

### Task 4: the web

**Files:** `web/src/features/chat/{api.ts,types.ts,components/RoomMenu.vue,lib/roomNotices.ts}`, `web/src/features/admin/{api.ts,pages/RoomsAdminPage.vue}`; tests `web/tests/{RoomsAdminPage,RoomMenu}.spec.ts`.

- [ ] Failing tests: the admin page's checkbox "Agents can use sudo in this room's computer" sends the PUT and shows the server's refusal; the room menu's "Reset the room's computer", for `canManage` only, asks first and then POSTs.
- [ ] The confirmation says: "Everything running stops, and whatever was installed goes. Files in /workspace stay." The notice: "{name} reset the room's computer." Vue suite and type check. Commit.

### Task 5: words

- [ ] README: the sudo, pip, room-machine and Git-window paragraphs, and an "Upgrading to the version where shared rooms have sudo" note (on by default; how to turn it off; every room's machine is replaced once and `/workspace` stays; a downgrade of the core alone gives every room root again, of the sandbox alone gives none and refuses a switched-off room's commands). Roadmap: D2 reversed. Commit.

Deploy: core, sandbox, runtime image and VM root, then on the live server: a room's `sudo apt-get install` and `podman info` work, a switched-off one refuses, a reset works; a person's `pip` folders are writable.
