# The simple install: design

Approved by the owner in conversation, 2026-11-28. Roadmap item 5a.3 (with T14, `auto` picking microVMs).

## Intent

Someone other than the owner installs Meshstead: a Linux x86_64 computer with Docker and KVM, `git clone`, one setup script,
`docker compose up -d`, and Meshstead runs with microVM workspaces. Today the sandbox alone takes eight hand steps (a host account
with linger, host Podman and its socket, cgroup delegation, six `.env` values, a boot unit, then `deploy/vm/setup.sh`), most of
them done by hand on the owner's install. The owner wants Meshstead "moving": installable by others.

## Goals

1. **One script, safe to run again:** `sudo deploy/setup.sh` makes everything an install needs and changes nothing a second run
   does not need to change. Then `cd deploy && docker compose up -d`: run from `deploy/`, which reads `deploy/.env` and its
   `COMPOSE_FILE`, so no `-f` and no `--project-directory` (my call: the layout stays; `keys.sh` and `backup.sh` keep reading
   `deploy/.env`).
2. **No host account, no host Podman, no cgroup delegation, no boot unit** on the default path. The sandbox's data belongs to a
   fixed user number, not a named account.
3. **microVMs by default (T14).** Where KVM works, workspaces are microVMs. Where it does not, Meshstead runs everything but the
   workspace tools, and Admin → Sandbox says why in one sentence. Never a silent fallback to a weaker wall.
4. **The container backend stays, frozen and opt-in,** and leaves the default path entirely: its compose file, its settings and
   its README section are its own, so deleting it later is removing one compose file, one project and one README section.
5. **The owner's install (APPSVR2) moves to the new layout** as part of this work and is its first real install.

## Non-goals

- Downloading a prebuilt root image or app images (owner: build during setup; a publishing pipeline comes with a public release).
- Rootless Podman (owner, 2026-11-28: "Revisit rootless. It has to be possible"): a follow-up of its own. Known blockers, to start
  it from: the sandbox's user number is remapped through the installing user's subuid range, so the folder's host owner is computed,
  not 10002; the KVM group reaches the container only with crun and `--group-add keep-groups`; and `podman-compose` is not Compose v2
  (T12 patched the same gaps inside the guest). Nothing in this project may make it harder: no Docker-only compose spelling.
- ARM, macOS, Windows without KVM, the hosted sandbox (roadmap item 8).
- Deleting the container backend, or moving container workspaces into microVMs.
- Sign-in with a name and password. Wanted (owner, 2026-11-28: some of the people who will use it have no device that does passkeys
  well), as a first-class way in with resets an admin can do; its own design, next after this one.
- An existing reverse proxy is left alone: an install that has one (the owner's Traefik) does not use the HTTPS file below.

## Anti-goals (a failure even if it works)

- The sandbox can read `deploy/.env`, the database, the core's files or the secrets key.
- Any loosening of the sandbox service's seal (read-only root, `cap_drop: ALL`, `no-new-privileges`, seccomp, the exact mount list).
- `auto` choosing containers by itself.
- A second run of setup replacing a secret, a key or a value the operator edited.
- sudo needed after setup (for upgrades, a re-run of setup, with sudo, is fine).

## Constraints

- Docker Engine with Compose v2 (APPSVR2: 29.1.3, Compose 2.40.3). **No buildx on APPSVR2**: plain `docker build` uses the legacy
  builder there, so nothing may need `docker build --output` or BuildKit-only Dockerfile syntax outside what `docker compose build`
  already uses.
- x86_64 only (`setup.sh` refuses others today).
- The root image must keep every file's owner, mode and extended attributes, `newuidmap`/`newgidmap`'s file capabilities included
  (T12 depends on them). `build-root.sh` checks them with `debugfs` after building; that check stays and fails the build loudly.
- The seal tests (`ComposeSealTests`, `ComposeOverrideTests`, `BackendLayoutTests`) are updated to the new layout, never loosened.

## The engine: Docker or rootful Podman (owner, 2026-11-28)

Both are supported and tested. Rootful Podman means `podman.socket` enabled as root, with Compose v2 (`docker compose` or the
`docker-compose` binary) pointed at it (`DOCKER_HOST=unix:///run/podman/podman.sock`). `setup.sh` finds the engine (Docker when
`docker info` answers, else rootful Podman when its socket answers; `--engine docker|podman` chooses), records it as
`MESHSTEAD_ENGINE` in `.env`, and builds and copies out with that engine's CLI (`podman build` and `podman run` take the same
arguments used here). The compose files use only what both engines' Compose v2 path accepts: no `!reset` (the HTTPS file overrides
`core`'s ports another way). After a reboot, Docker restarts the services itself; under Podman, setup says to enable
`podman-restart.service` (a host change it does not make). The clean install is run once on each engine.

## Approaches considered

**Where the sandbox's data lives** (machines' disks, the root image, nightly backups). It must not be the installing user's: a
sandbox running as that user could read `deploy/.env`.

1. **A host folder made once with sudo (chosen).** `setup.sh` makes `/var/lib/meshstead/sandbox`, mode 0700, owned by a fixed
   number (default 10002). Backups and restores stay plain paths; off-site copies are an ordinary `rsync`. Costs one sudo, at setup.
2. A Docker named volume, no sudo at all. Backups live under `/var/lib/docker/volumes/…`, reached through `docker run` or root.
   Not chosen: easy access to backups matters more than one sudo.
3. Keep a host account and script its creation. Not chosen: the account and its Podman exist only for the container backend
   and for building the root image, both of which leave the default path.

**Where the root image comes from:** built during setup (chosen, owner) versus downloaded prebuilt (later, with a release).

## The design

### Setup (`deploy/setup.sh`, run with sudo from the repository; replaces `deploy/vm/setup.sh`)

In order, each step idempotent:

1. **Checks:** x86_64; Docker and Compose v2 present; `/dev/kvm` exists and its group is not root's. No KVM is not an error:
   setup goes on without the microVM parts and says so at the end.
2. **`deploy/.env`** (made from `.env.example` when missing, owned by the user who ran sudo, mode 0600; `deploy/` mode 0700). A value
   already set is never replaced, except `MESHSTEAD_KVM_GID` when `/dev/kvm`'s group changed (as today). Written when unset:
   `POSTGRES_PASSWORD`, `MESHSTEAD_SANDBOX_TOKEN`, `MESHSTEAD_EGRESS_TOKEN` (random, `openssl rand -hex 32`);
   `Meshstead__PublicUrl` (from `--url`, from `--domain` as `https://<domain>`, else asked once on a terminal; setup refuses to finish
   without it);
   `MESHSTEAD_HOST_ADDRESSES` (from `hostname -I`, in the form the README requires); `MESHSTEAD_SANDBOX_UID`/`GID` (10002);
   `MESHSTEAD_SANDBOX_DIR` (`/var/lib/meshstead/sandbox`); and, with KVM, the KVM group, memory, CPUs and limit as
   `deploy/vm/setup.sh` writes them today, and `COMPOSE_FILE=compose.yaml:compose.microvm.yaml`.
3. **The secrets key:** `deploy/keys.sh init` when no key exists (it prints the recovery key once; setup says to keep it).
4. **The sandbox folder:** `<MESHSTEAD_SANDBOX_DIR>` and its `vm/` tree, made as that user number (never `install -d -o` as root on
   a path a link could redirect: the existing rule in `deploy/vm/setup.sh`).
5. **The images:** `docker compose build` (core, sandbox) and, with KVM, the root image (below). Network-bound; about 15 minutes the
   first time.
6. **The end:** a short summary (my call: setup never changes the installing user's groups; when that user cannot run `docker`
   without sudo, the summary says so and names the two choices, joining the `docker` group, which is root-equivalent, or sudo): what was made, what was left as it was, whether workspaces will be microVMs or off (and why), the
   next command (`docker compose up -d`) and how to get the setup link.

Setup stops and starts no container. Run again after an upgrade (it rebuilds the images and the root image, and leaves `.env` and the
key alone).

### The root image without Podman

`build-runtime.sh` and `build-root.sh` today build the runtime image, the guest image and `root.img` in the sandbox account's
rootless Podman. New: the same Dockerfiles built with `docker build` (runtime image, then guest image `FROM` it), then a builder
image whose build stage runs `mkfs.ext4 -d` over the guest image's root, copied in with `COPY --from` as root inside the build (so
owners are the image's), then the existing `debugfs` checks; `root.img` and `root.json` are taken out with a `docker run` of that
image as the sandbox user number, writing into `<dir>/vm/shared` with the existing `.partial`-then-rename. cloud-hypervisor and the
kernel are fetched by `deploy/vm/fetch.sh` as today.

**Unproven, so the plan's first task is a spike:** that the legacy builder's `COPY --from` keeps the file capabilities, and that the
result boots and runs T12's rootless Podman. If it does not, the fallback is the same build stage reading the guest image's
filesystem from `docker save` (layer tars keep xattrs), still inside a build. If neither keeps them (my call): the builder stage sets
`newuidmap`'s and `newgidmap`'s capabilities itself with `setcap`, and the `debugfs` check, which already names them, proves the
result; a capability the guest image gains later must be added to that list and the check. Keeping host Podman for the build is
not an option (it breaks goal 2). The plan says which route, from the spike.

### Compose

- `compose.yaml` (the default): `postgres`, `core`, `sandbox`. The sandbox runs as `MESHSTEAD_SANDBOX_UID:GID`, mounts
  `<MESHSTEAD_SANDBOX_DIR>` at `/run/meshstead-egress` (the path the service already uses) and `/etc/localtime` read-only, and
  nothing else. No Podman folder, no `Sandbox__Endpoint`, no `SharedDirectoryOnHost`.
- `compose.microvm.yaml`: `/dev/kvm`, the KVM group, the caps, `init: false`, the shared folder read-only. It no longer has to hide
  the Podman folder (there is none).
- `compose.containers.yaml` (new, opt-in, frozen): the Podman folder mount and every container-backend setting, and
  `Sandbox__Backend: containers`. Its README section keeps today's eight steps.
- A server without KVM runs `compose.yaml` alone: the sandbox starts, has no backend, and says why.
- `compose.https.yaml` (new, opt-in, owner's choice): Caddy in front of `core`, publishing 80 and 443, getting a Let's Encrypt
  certificate for one domain itself. Setup adds it to `COMPOSE_FILE` when run with `--domain <name>` (or when asked and given a domain),
  sets `Meshstead__PublicUrl` to `https://<name>` and the proxy's address in `Meshstead__Proxy__KnownProxies__0` (Caddy's fixed address
  on the compose network), and checks that ports 80 and 443 are free. Without it, `core` stays published on port 8780 as today, for an existing
  proxy (APPSVR2's Traefik dials `10.0.0.11:8780`). Passkeys need HTTPS everywhere but `http://localhost`, so the README says plainly: a domain with this file, your own proxy,
  or `tailscale serve` for a private network with no public domain (the route given for a home server).

### Settings

The Podman settings (`Endpoint`, `SharedDirectoryOnHost`, the egress check against the Podman folder in `EgressSettings`) move out of
the neutral `SandboxSettings` into the container backend's own settings, read only when it is registered. `BackendLayoutTests` gains
the rule that the neutral settings name no Podman setting.

### Backend choice (T14)

`Sandbox:Backend` stays `auto | microvm | containers`, with `auto` the default. `auto` now means: microVMs when every doctor check
passes, otherwise **no backend**: the sandbox runs, `/status` says the doctor's sentence, and every workspace call answers that
workspace tools are off on this computer (the core already shows a missing sandbox's state). `containers` is only chosen when set.
`microvm` keeps refusing to start on a failing check.

When to look again (my call): with no `/dev/kvm` given to the service (compose without the microVM file), the choice is final for the
process: no backend, and the reason. With `/dev/kvm` given and a later check failing (a probe boot timing out during a slow reboot),
`auto` exits non-zero after logging the sentence, so `restart: unless-stopped` retries it, as `microvm` already is; this replaces
the boot unit's wait. The admin page shows the sandbox unreachable meanwhile, and the log says why.

### APPSVR2

It keeps its existing folder and user number through `.env` (`MESHSTEAD_SANDBOX_DIR` set to today's egress folder, uid 1002), so its
workspaces and backups do not move. The deploy: back up, set those two values, run `sudo deploy/setup.sh` (it must leave every other
value alone, which this checks), `docker compose up -d`. Then the boot unit is removed (copied to `~/rollback/` first, with the owner's
yes, since it is a host change). The `meshstead-sandbox` account and its Podman stay, unused, until the owner says otherwise.

### Docs

The README's "Deploying" and "The sandbox" sections are rewritten around the new path: what you need, the two commands, what setup
asks, what it made, upgrading, no KVM. The container backend's eight steps move to their own section, marked frozen. The deployment
reference gets the new routine (setup replaces `build-runtime.sh` and the sudo step).

## Tests (proportionate)

- The HTTPS file: `docker compose config` with it lists Caddy publishing 80/443 and `core` unpublished; a certificate is not
  fetched in tests (no public name), so the clean-VM run uses `tailscale serve` or localhost, and says which.
- A clean-VM install, done once by hand on a throwaway VM with nested KVM if one can be had on APPSVR2 (not tested before, roadmap):
  setup, up, setup link, a workspace command, a second run of setup changing nothing.
- The seal tests updated to the new mount lists; `BackendLayoutTests`' new settings rule.
- `BackendSelection`: `auto` with a failing doctor gives no backend and the doctor's sentence; `containers` only when set.
- The shell scripts' existing tests (`DeployScriptTests`) extended for the idempotent `.env` writes: a second run changes nothing; a
  set value is kept.
- The microVM KVM suite on a root image built the new way (the T12 container rows prove the file capabilities).

## Left to the builder

The exact layout of the builder Dockerfile; how setup asks for the URL without a terminal (`--url` is required then); the wording
of the summary and of the no-backend sentence (plain, one sentence each); whether `deploy/vm/setup.sh` stays as a thin wrapper for
one release.
