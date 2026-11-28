# Containers in a workspace microVM (T12): design

Written 2026-11-27. Owner: Jeff. Status: draft for the owner's approval.

## Intent

An agent works in a workspace, which on this install is a microVM of its own (cloud-hypervisor, its own kernel). Agents need to
run containers inside it the way a developer does: start a project's stack (`docker compose up` with a database next to the
app) to test against, and build images and push them to a registry. The owner does not publish images, but the next person to
install Meshstead might, so publishing is in.

This is item 2 of the roadmap's "Next" list, and it is half of what lets the old container backend be deleted (the other half
is T13, moving workspaces across and backups).

## What exists today (checked 2026-11-27)

- In a microVM, any workspace whose commands have sudo can already run rootless `podman` and `podman-compose`: a person's own
  workspace, and a shared room's while `MESHSTEAD_SANDBOX_ROOM_ROOT` is on (the default since 2026-11-25). One KVM test proves a
  nested run and build from a loaded image (`BootHarnessTests.nested_podman_runs_in_the_stock_kernel`).
- The guest copies the container backend's Podman settings (`deploy/workspace/containers/`): the `vfs` image store (every layer
  stored whole; a 250 MB image takes about 900 MB) and `netns = "host"`, so every container shares the machine's network.
- The workspace has no network interface. Commands reach the internet through the proxy on `127.0.0.1:3128` in the machine,
  which goes to the core's guard (https only, by name, under the admin's network switch).
- The agent is told about containers by `PlatformPrompt` from the agent's `containers` flag, which is a container-backend
  setting. Under microVMs an agent without the flag is told "Containers (Docker, Podman) can't run in this workspace", which
  is false there; the admin checkbox says nothing about microVMs.

## What the spike found (throwaway test in a real VM on APPSVR2, 2026-11-27)

| Question | Answer |
|---|---|
| overlay image store, rootful and rootless, with the store on `/workspace` | works (`GraphDriverName` = overlay) |
| rootless overlay store at the image's own place (`/var/lib/meshstead-containers/…`, on the machine's overlayfs root) | works: load, run (second spike, after the builder check) |
| rootless overlay store in a folder of the layer disk bound over that place | works (kept as the fallback) |
| a container on the machine's network reaching `127.0.0.1:3128` | works |
| `--add-host db:127.0.0.1` | works (`getent hosts db`) |
| a compose file whose `web` calls `db:5432` by name, run with a generated override (every service `network_mode: host`, every service name in `extra_hosts` as `127.0.0.1`) | works, file unchanged |
| plain `podman-compose up` | fails: it makes a per-project network, and netavark cannot (below) |
| a network bridge, nftables, iptables | not in the guest kernel (`create bridge: Operation not supported`; no `/proc/sys/net/netfilter`) |
| aardvark-dns, pasta in the image | not installed (netavark is installed, and cannot make a bridge) |

The stock kernel is the cloud-hypervisor project's minimal one. Real per-container networks need a bridge and netfilter, so they
are impossible with it.

## Approaches

- **A. Stock kernel, every container on the machine's network (chosen by the owner, 2026-11-27).** The faster store, a `docker`
  command, and service names pointed at `127.0.0.1`. Most compose stacks and all builds and pushes work; two services that want
  the same port clash, and `-p` publishing is meaningless. No new upkeep.
- **B. A kernel with container networks** (Debian's cloud kernel, maintained by Debian). Compose files and `-p` work as on any
  Linux box, at the cost of a second kernel to boot, ship modules for and follow. Left for later, if port clashes bite.
- **C. Real Docker inside the VM.** A second engine to build, patch and secure; dropped, since a `docker` command over Podman
  covers nearly all of it.

## Goals

1. **Containers in every microVM workspace that has sudo**, whatever the agent's `containers` flag says: a person's own
   workspace and a shared room's with room root on. (Rooms without root: see "Rooms without root" below.)
2. **The overlay store** for nested images in microVM guests, at the image's existing store path: a guest-only `storage.conf`.
   The container backend keeps `vfs` (it is frozen; native overlay cannot sit on its container's overlay root). If a build
   (copy-up, whiteouts across layers) fails on the overlayfs root, the fallback is a folder of the layer disk (`/dev/vdc`, a
   directory beside the overlay's upper, never the upper itself) bound `nosuid,nodev` over the store path by `guest-init`
   before it detaches the layer.
3. **Compose stacks run as written** when their services use distinct ports: `docker compose`, `docker-compose` and
   `podman-compose` all run Podman's compose with a generated override that puts every service on the machine's network and
   maps every service name (and any `container_name`, `hostname` and network alias) to `127.0.0.1`. **No pods** (my call,
   2026-11-27): the override turns podman-compose's pod off, so Podman's own catatonit stays out of its view and the idle
   rule is untouched.
4. **A `docker` command** that runs `podman` with the same arguments, so instructions written for Docker work.
5. **Pulls, builds and pushes through the guard.** A pull, a build's `RUN apt-get`/`npm install`, and a push to a registry on
   443 go through the proxy like any other command, under the network switch and the https-only rule. Containers get the proxy
   variables, and builds get them as build arguments (Podman's defaults; the tests prove it).
6. **The truth in every text.** Under microVMs, the workspace block tells the agent containers are available, that every
   container shares the machine's network (reach a service as `localhost:<port>` or by its compose name, `-p` does nothing,
   two services cannot listen on one port), that images live in the machine (an undo keeps them, a reset or a new runtime
   image removes them), and that `docker` is Podman, and that this holds wherever its commands have sudo. The admin checkbox
   reads, under microVMs, ticked and disabled with `Always on where commands have sudo: this sandbox runs each machine as a
   microVM.`; the stored flag is kept for the container backend.
   **What decides "under microVMs"** (my call): the sandbox's status `Containers` (from the root image's
   `meshstead.containers` label, `RootImage.cs`), which the core already reads; an image without the label keeps today's
   texts. `PlatformPrompt` gets that one boolean; it does not learn room or room-root (see below).

## Non-goals

- Separate container networks, `-p` publishing, port remapping (approach B, later).
- A Docker daemon or Docker's socket in the VM. Tools that need a Docker socket (testcontainers, `docker compose` v2's own
  binary) are out; Podman's socket may be a later item.
- Registry credentials managed by the core (as `gh` signing is). An agent logs in with a token a person gives it, like any
  other secret typed into the workspace; Podman keeps it in the machine.
- Any change to the container backend, beyond leaving it as it is.
- Containers in a scheduled check's scratch workspace (it has no network and a read-only system; unchanged).

## Anti-goals (a failure even if it works)

- Anything that weakens the wall between the agent and APPSVR2: no new device, no new host access, no network interface in
  the machine, no path around the guard. Containers share the machine's network, which has only loopback and the proxy.
- Telling an agent something false about what its workspace can do.
- A guest that never goes idle because of a container left behind by compose (the idle check must still see real work only;
  see "Idle" below).

## Rooms without root (`MESHSTEAD_SANDBOX_ROOM_ROOT=false`)

The 2026-11-19 microVM plan's T12 rows cover a room machine with no root: sudo not runnable, file-capability `newuidmap` with
no-new-privileges off, the sudo-restore and loader-plant probes, the sysctls. **Decided (my call, from the code):** `guest-init` mounts
a non-person root `nosuid`, which also turns off `newuidmap`'s file capabilities, so rootless Podman cannot run in a room
machine without root. Rooms without root get no containers in this work, and it becomes a later item. The texts stay true by
saying "wherever your commands have sudo" (an agent in such a room has none). One KVM run confirms it; the room-integrity rows
that exist for the rootless room profile must still pass.

## Idle

`guest-busy` must not count Podman's own helpers (it already ignores the rootless pause process). A compose stack left running
counts as work, as today: the machine stays awake while services run, and the agent is told to stop them when done
(`docker compose down`). With no pods (Goal 3) nothing new is counted or hidden; one KVM row shows a stopped stack lets the machine go idle.

## Disk

Images live in the machine's writable layer (`Sandbox:LayerDiskGb`, 32 GB by default). With overlay an image takes about its own
size. Existing `vfs` stores need no migration: a new runtime image replaces every machine's layer, so the old stores go with it,
and nested images are re-pulled on demand. The disk warning (`Sandbox:DiskWarnMb`) stays.

## Tests (proportionate; KVM rows run on APPSVR2 as the test account)

- A person's machine and a room's: pull a pinned image through the real guard, build a two-step image whose `RUN` needs the
  network, run it; the store is overlay. With the network switch off, the pull is refused.
- A compose file whose service calls another by name works unchanged through `docker compose`.
- A push to a registry is not tested against a real registry; a push attempt reaching the guard is enough (logged destination).
- `PlatformPrompt` texts exact for each backend; the checkbox text and state for each backend.
- Rooms without root: the existing integrity rows still pass (and T12's rows if containers are kept there).

## Left to the builder

Where the `docker`/compose wrappers live (root-owned, in the guest image only), how the override is written (next to the
project's files under a name that cannot collide, or in the machine's temp space), how the core learns the backend for the
prompt (the sandbox's status already reports `Containers`), and the exact prompt wording within the facts above.
