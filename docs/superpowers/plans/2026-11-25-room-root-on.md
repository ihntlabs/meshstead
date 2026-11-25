# Root In Shared Rooms Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A shared room's VM has sudo, as a person's has, so a group can install what it needs; whoever looks after the room can reset its machine; an operator can turn root in rooms off for the installation.

**Owner ruling (Jeff, 2026-11-25):** rooms get root, on by default, the agents are told the machine is shared, and there is a way to reset it. This reverses D2 of `2026-11-19-microvm-sandbox-backend.md` ("No root in a room's VM") and the default of `2026-11-25-room-root.md`, whose sealed room stays as what the setting turns to.

**Not here, to be told to the owner:** the off switch was proposed per room, in the web. Codex showed that a per-room switch carried by the core's requests can be undone by a delayed request and lost by a restart; done properly it needs a versioned policy kept by the sandbox. An installation setting the service reads at its start has none of that: a restart ends every VM, and a kept layer made under the other setting is replaced.

**Architecture:** The guest has both profiles already: a room with root boots `meshstead.profile=person`, one without boots `room`. A room's machine record says which it was made with (`room-root` or `room`), so `DifferenceAsync` replaces a machine of the other kind with a fresh layer (`/workspace` stays). No protocol, header or core flag changes. The container backend (frozen) never gives a room root and ignores the setting.

**Spec:** this file; `docs/superpowers/plans/2026-11-19-microvm-sandbox-backend.md` (profiles); `docs/superpowers/specs/2026-11-23-credential-brokered-git-design.md` ruling 6.

## What the owner accepts

- One member's agent, or a page it was made to obey, can change the system every other member's commands run in, until the machine is reset or replaced, and can falsify what those commands and the room's file reads, downloads and new undo points show. Members already share `/workspace`, `$HOME` and the user; root makes such a change deeper and harder to see.
- A connected Git provider works in a room in the network window of its owner's command, which opens before the command starts (ruling 6, accepted 2026-11-23: any process in that workspace can use it then). No token is in the VM. Root lets a left-behind process wait for that window more reliably, and read or change what passes through the in-VM proxy.
- A member with root can make the room's VM unusable, or have it quarantined (which a reset does not lift). A reset replaces the system, not `/workspace`.

## Global Constraints

- Scratch VMs and the container backend are unchanged; a person's VM but for Task 2.
- A room made sealed never runs on a layer a root wrote: any machine whose record is not the kind wanted is replaced before a command runs.
- Reset: the room's owner or an admin.
- Tests: what a person would write.

## Codex review (2026-11-25, verdict: revise)

Taken: the per-room switch dropped for a service setting (1, 2, and 3's reuse of a key across profiles); `room-root` accepted by the record's validation; what a rooted room can falsify, the real Git window, and that a reset keeps `/workspace` are said (4, 5, 6); tests trimmed; the existing record-bearing look reused (7). Not taken: a host-side cap on a zip (any room process can shape a zip today, and nothing of it is kept on the host); an error from Reset for a quarantined room (its commands and Admin → Sandbox say so already); dropping Task 2 (a group cannot `pip install` without it), which now refuses a link in any part of the path. Noted: nightly backups cover Podman volumes only (roadmap, unchanged here).

Second pass: the compose file's name, the timeout test's same-VM assertion and the upgrade note taken.

## Review Focus

1. A kept room machine of the other kind, asleep or running at the service's start: replaced, `/workspace` kept. (Task 1)
2. A process started with sudo in a room ends at the command's timeout. (Task 1)
3. A plain member, a person outside the room, a private room: no reset. The sandbox down: it says so and nothing is recorded. (Task 3)

---

### Task 1: the sandbox

**Files:** Modify `src/Meshstead.Sandbox.Abstractions/{SandboxSettings,MachineProfile,Machines}.cs`, `src/Meshstead.Sandbox/SandboxRunner.cs`, `src/Meshstead.Sandbox.MicroVm/{MicroVmBackend,MachineState}.cs`, `deploy/compose.yaml`, `deploy/.env.example` (if it has one). Test `tests/Meshstead.Sandbox.MicroVm.Tests/VmLifecycleTests.cs`.

**Interfaces (produces):** `SandboxSettings.RoomRoot` (`bool`, default true; `MESHSTEAD_SANDBOX_ROOM_ROOT`); `IMachineBackend.KillerOf(string key)` (default: `MachineProfile.KillerOf`; microVM: root for a room when `RoomRoot`); `MachineProfile.Variables(kind, imagePath, bool roomRoot = false)`.

- [ ] Failing KVM test `a_room_has_root_unless_it_is_turned_off`, replacing `a_room_has_no_root_and_a_person_has`: in a room `sudo -n id -u` prints 0, `PIP_REQUIRE_VIRTUALENV` is unset, and root leaves a set-user-id copy of `id` in `/usr/local/bin` and a file in `/workspace`; a second service on the same folder with `RoomRoot` off finds the file, not the copy, and has what the replaced test asserted (no sudo, `NoNewPrivs: 1`, no capabilities, `nosuid,nodev`, passwd kept). And a room's `sudo sleep` that times out is gone afterwards in the same boot of the VM (best effort against guest root: the VM's end is what ends a process that will not go).
- [ ] Implement: one mapping from kind and setting to (guest profile, record kind), used by compare, create and wake. Sandbox and MicroVm suites. Commit.

### Task 2: `pip install` as typed in a VM

Found 2026-11-25 on the live server: in a person's VM `/usr/local/bin` and Python's site folder are root's, so `pip install` as typed cannot work, though the prompt and the README say it does. The container backend runs `agent-dirs` at each start; nothing does in a VM.

- [ ] Failing KVM assertion: the agent can write both folders in a person's VM and a rooted room's, and not in a sealed room's.
- [ ] `deploy/vm/guest-init`, profile `person`, before the pivot: the lower's `chown -h 10001:10001` of the two folders in `/mnt` (the folders only), skipped when any part of the path is a link. Commit.

### Task 3: reset

**Files:** Create `src/Meshstead.Web/Lifecycle/ResetRoomMachine.cs`, `tests/Meshstead.Web.Tests/Lifecycle/ResetRoomMachineTests.cs`. Modify `src/Meshstead.Core/Rooms/RoomRecords.cs`, `web/src/features/chat/{api.ts,types.ts,components/RoomMenu.vue,lib/roomNotices.ts}`, `web/tests/RoomMenu.spec.ts`.

**Interfaces (produces):** `POST /api/rooms/{roomId}/machine/reset`: the managed-room gate; `ISandboxClient.StopAsync(WorkspaceKey.ForRoom(id))` (the sandbox removes the machine, its layer with it, and keeps `/workspace`); then `RoomEventKind.MachineReset` (added at the enum's end) audited and announced. 204; 503 and nothing recorded when the sandbox cannot be reached.

- [ ] Failing tests: owner 204, the sandbox asked for that key, the notice there; plain member 403, private room 404, sandbox down 503 and no notice. Web: the menu's "Reset the room's computer", for `canManage` only, asks first ("Everything running in it stops, and what was installed goes. Files in /workspace stay."), then POSTs. Notice: "{name} reset the room's computer."
- [ ] Implement. Web and Vue suites. Commit.

### Task 4: words

- [ ] The prompt's workspace block: a shared room's machine has sudo too unless it was turned off (`sudo -n true` shows); everyone in the room shares it, so install what the task needs, and ask before removing or replacing what others may use; where sudo is refused, a venv under `/workspace`. README: the sudo, pip, room-machine and Git-window paragraphs, the setting, and an upgrade note (every machine, a person's too, is replaced once by the new guest image: packages outside `/workspace` go; changing the setting needs the sandbox container recreated). Roadmap: D2 reversed. Core and Web suites (prompt tests). Commit.

Deploy: core, sandbox, runtime image and VM root; then on the live server a room's `sudo -n id` and `podman info`, and a person's and a room's pip folders.
