# Deployment reference (the live install on APPSVR2)

Written 2026-11-20. Everything here was done by hand on this install; where a step is unproven it says so. Never print
`deploy/.env`. Deploys of reviewed work are pre-authorised by the owner: do them without asking, and tell him what you did
and what you saw afterwards. Anything destructive beyond the routine below, or any new host change, is his to approve.

**Layout note (2026-11-29).** The code now installs with `sudo deploy/setup.sh` and `docker compose up -d` (README, "Install"): no host
account, no host Podman, no boot unit; the sandbox's data folder is `MESHSTEAD_SANDBOX_DIR` (this install's `MESHSTEAD_EGRESS_DIR`
is the same folder under its old name, and setup writes the new name from it). This host moved to it in deploy 37 (2026-11-29, `roadmap.md`, "Live"): the boot unit is gone; the sandbox account and its Podman
are still there, holding only the rollback images of the old layout. The routine below is written for this layout.

## The install

- Host: APPSVR2, `jeff@10.0.0.11` (24 cores, 28 GB, Ubuntu, Docker 29.1.3 with Compose 2.40.3). It is also the owner's
  development machine and runs unrelated containers (`atlas-*`, `ccs-dev-*`, `nine-router`, `beefy*`): do not touch them.
- Tree: `/srv/porchlight` = a `git archive` of one commit plus a `REVISION` file (the short sha). `deploy/.env` and
  `backups/` live inside it and must survive every sync. HTTP on `localhost:8780`.
- Compose project `porchlight` in `/srv/porchlight/deploy`: `postgres` (pgvector pg17), `core` (image `meshstead:local`),
  `sandbox` (image `meshstead-sandbox:local`).
- The sandbox account `meshstead-sandbox` (uid/gid 1002, no groups, no sudo) owns the rootless Podman that runs workspace
  machines on the container backend, the egress folder `/home/meshstead-sandbox/.local/share/meshstead/egress`
  (`MESHSTEAD_EGRESS_DIR`, mode 0700) and, for microVMs, `<egress>/vm`. The runtime image lives in that account's Podman.
- Test account `meshstead-vmtest` (kvm group, linger, one restricted key): runs the microVM tests with real KVM. Its undo is
  logged in `.superpowers/sdd/microvm/host-changes-vmtest-account.log` in the owner's checkout.
- `/dev/kvm` is `root:kvm` mode 660 with an ACL; `jeff` is not in the kvm group and must not be added.
- Nightly backup: `15 3 * * *  /srv/porchlight/deploy/backup.sh` (log `/srv/porchlight/backups/backup.log`). It passes
  `-f compose.yaml`, which is fine for Postgres.
- Proxy: Traefik on 10.0.0.56 terminates TLS and reaches the core from that address, which `deploy/.env` names in
  `Meshstead__Proxy__KnownProxies__0` (checked 2026-11-29 that `.env` names it). Keep it so: forwarded headers are honored only
  from a listed address, and the password routes' limit (10 tries a minute) is per client address only when
  `Meshstead:Proxy:KnownProxies` names the proxy. Without it every request comes from the proxy's address, so the limit is
  install-wide and one person's mistyping blocks everyone's password sign-in for a minute. If the proxy moves, update the `.env`.
- Boot (**gone after Task 8**: with the owner's yes the unit is copied to `~/rollback/`, disabled and removed; Docker restarts the
  sandbox itself and, under `auto`, a failed doctor check exits and is retried, so no unit is needed. Do not reboot to test it).
  Until then: `/etc/systemd/system/meshstead-sandbox-up.service` (a oneshot as `jeff`) waits for
  `/run/user/1002/podman/podman.sock` and runs `docker compose -p porchlight -f /srv/porchlight/deploy/compose.yaml up -d
  --no-deps sandbox`. **That `-f` ignores `COMPOSE_FILE`.** Once `compose.microvm.yaml` is in `COMPOSE_FILE`, the unit must
  use `--project-directory /srv/porchlight/deploy` instead of `-f`, or a reboot starts the sandbox without `/dev/kvm` and,
  under `microvm`, it refuses to start. The deploy folder has no `compose.override.yaml` (checked 2026-11-20), so
  `--project-directory` loads nothing extra. Copy the unit to `~/rollback/` before editing; `sudo systemctl daemon-reload`.

## The deploy routine (containers or microVMs)

Each step is verified before the next. Stop and roll back on any surprise.

Run every compose command from `/srv/porchlight/deploy` and include `--project-directory /srv/porchlight/deploy`. On deploy 16,
`exec`/`up` invoked from `/home/jeff` with the flag alone failed to find `compose.yaml`; the working-directory form succeeded.

0. **Disk and gate.** `df -h /` on the host (clean old test copies if above ~75%). Make a detached worktree of the exact
   commit (`git worktree add --detach <path> origin/dev`). Run the full suites with the helper scripts, one at a time:
   Core, Sandbox, Sandbox.Containers, Web with `remote-test.sh`; the microVM project with `remote-test-vm.sh`. Run them in
   the foreground; wait for `exit=`. Record the totals. Known flakes: see `README.md` here.
1. **Stage.** `git archive --format=tar <FULLSHA> | ssh jeff@10.0.0.11 'rm -rf ~/deploy-stage && mkdir ~/deploy-stage && tar -x -C ~/deploy-stage'`
2. **Dry run.** `rsync -a --delete -n -i --exclude=/backups --exclude=/deploy/.env ~/deploy-stage/ /srv/porchlight/` and read
   every `*deleting` line: a plain extract leaves stale source files that break the build. The only expected deletion
   outside moved sources is `REVISION`. `deploy/.env.bak-*` backups also show as deletions: add `--exclude='/deploy/.env.bak-*'` to
   both rsyncs.
3. **Safety net.** `docker tag meshstead:local meshstead:<OLD>`, the same for `meshstead-sandbox`, and for the runtime image in
   the sandbox account's Podman (`sudo -u meshstead-sandbox podman tag ...`, with `XDG_RUNTIME_DIR=/run/user/1002`);
   `cp -a /srv/porchlight ~/rollback/porchlight-<OLD>`; a database dump
   `docker compose exec -T postgres sh -c 'pg_dump -U "$POSTGRES_USER" -d "$POSTGRES_DB" -Fc' > /srv/porchlight/backups/meshstead-pre-<NEW>.dump`
   with `umask 077`; check it with `docker compose exec -T postgres pg_restore -l < dump | wc -l` (the host has no
   `pg_restore`).
4. **Sync for real** (the same rsync without `-n`), `printf <shortsha> > /srv/porchlight/REVISION`, then build detached:
   `nohup sh -c "docker compose build core sandbox > ~/deploy-build-<NEW>.log 2>&1; echo BUILD_EXIT=\$? >> ~/deploy-build-<NEW>.log" &`
   and watch for `BUILD_EXIT=0`. The live containers keep serving the old build meanwhile.
   Then `sudo /srv/porchlight/deploy/setup.sh` (it needs root: it makes the data folder's tree as the sandbox's number). It rebuilds
   every image, the runtime image, the guest image and the microVMs' root, and rewrites `.env` only where a value is unset (it never
   prints one), so run it on every deploy, after the compose build or on its own (`--no-build` skips the images). Core and sandbox go
   up together in step 5. Check that `root.img` is new. Tag `meshstead-guest-root:local` and `meshstead-sandbox-runtime:local` with the old
   revision first (in the engine; the old layout's copies are in the sandbox account's Podman, as in step 3). Protocol 7 (`gh` in the workspace) is one: a core of 7 refuses a
   connected person's command on a sandbox below 7. After it: `gh --version` in a workspace says 2.105.0, and a connection made before
   it is connected again for uploads and for the commit identity.
5. **Up.** `docker compose up -d`; wait for `core` healthy; run the smoke list below.
6. **Clean up and record.** Remove `~/deploy-stage`. Update the "Live" section of `roadmap.md`: revision, rollback images,
   rollback tree and dump names, what was checked.

Marten schema changes are additive, so the previous build runs on the new schema; the dump is the last resort.

### Smoke list (all must hold)

`/` 200, `/healthz` 200, `/api/rooms` 401, `/api/jobs` 401, one route the deploy added answers 401 not 404; restarts 0 on
all three containers; 0 rows in `wolverine_dead_letters`; row counts intact; the timer agent
`wolverine-recurring-timer:///jobs-tick` started; new `mt_doc_*` tables exist (query with SQL on stdin: `$$` in an ssh
one-liner expands to a pid); the core log has no errors (the Npgsql libgssapi_krb5 line is harmless); under the container
backend the sandbox log shows the seccomp profile line (under microVMs, `/proc/1/status` in the sandbox says `Seccomp: 2`). Drive the UI with a login only if the owner asks.

### Rollback

Restore `~/rollback/porchlight-<OLD>` over `/srv/porchlight` (keep `.env` and `backups/`), `docker tag meshstead:<OLD>
meshstead:local` (and the sandbox, and the runtime image), `docker compose up -d`. Restore the boot unit from `~/rollback/`
if you changed it (before Task 8 only). Remove `MESHSTEAD_SANDBOX_BACKEND` and the `COMPOSE_FILE` line (or set `containers`) if going back to
containers.

## First microVM deploy (done 2026-11-20; the old layout, kept as history)

This was done on 2026-11-20 (result under "Live" in `roadmap.md`), by hand, on the layout the simple install replaced. A new install
follows the README's "Install" instead; the steps below name the old files (`deploy/vm/setup.sh` is now a stub that runs
`deploy/setup.sh`). The order that worked: gate, stage, dry run, safety net, real
sync and `REVISION`, then `setup.sh` and the compose build both detached (about 15 minutes), then
`docker compose --project-directory /srv/porchlight/deploy up -d` (it recreated both core and sandbox, so no separate
`--force-recreate` was needed), then the checks, then the boot unit. To read the sandbox's status without a login, call
`GET http://<sandbox container ip>:8090/v1/status` from the host with `Authorization: Bearer <MESHSTEAD_SANDBOX_TOKEN>`
(read the token from `.env` into a shell variable inside the ssh command; never echo it). The same API runs a command:
`POST /v1/workspaces/r-<32 hex>/runs` with `{"command":"...","stdin":null,"timeoutSeconds":60}`, and
`DELETE /v1/workspaces/<key>` removes the throwaway workspace.

After steps 0-4 of the routine (the sync happens before `setup.sh`, because the script is part of the tree):

1. `sudo /srv/porchlight/deploy/vm/setup.sh` (now `sudo deploy/setup.sh`, which also writes the tokens and the number and folder when
   unset). It needed `MESHSTEAD_SANDBOX_UID/GID` and `MESHSTEAD_EGRESS_DIR` already in
   `.env` (they were). It wrote `MESHSTEAD_KVM_GID`, `MESHSTEAD_SANDBOX_MEMORY_MB` (half the computer's memory, here about
   14 GB), `MESHSTEAD_SANDBOX_CPUS` (CPUs less one), `MESHSTEAD_SANDBOX_LIMIT_MB` and `COMPOSE_FILE=compose.yaml:compose.microvm.yaml`
   to `.env`, makes `<egress>/vm`, and runs `deploy/build-runtime.sh` (fetches the pinned cloud-hypervisor and kernel, builds
   the runtime and root images; long and network-bound). It stops and starts nothing. Read the memory and CPU values it
   chose and tell the owner; they cap every machine together.
2. Build core and sandbox detached (step 4 above), now with the override in `COMPOSE_FILE`.
3. Set `MESHSTEAD_SANDBOX_BACKEND=auto` first (the default). Then under `auto` a failing doctor check made it fall back to containers
   and show the reason (since the simple install, `auto` never falls back: with KVM given and a check failing it exits and is
   retried, with no KVM given it runs no backend); under `microvm` it refuses to start. When the Admin -> Sandbox page shows `Isolation: microVM` with
   no warning, you may set `microvm`; both are per installation. Existing container workspaces are disposable and are not
   migrated: they do not appear under microVMs.
4. `docker compose --project-directory /srv/porchlight/deploy up -d` and then
   `docker compose --project-directory /srv/porchlight/deploy up -d --force-recreate sandbox` (this ends every running
   machine). From now on always pass `--project-directory`, never `-f deploy/compose.yaml`.
5. Change the boot unit as described under "The install", and check it with `systemctl cat`. Do not reboot the host to test it.

### microVM post-deploy checks

Unproven until this first deploy, so look at each one and report, do not assume:

- Admin -> Sandbox shows `Isolation: microVM` and the machines running; the sandbox log shows the doctor passed and its
  probe machine booted.
- Inside the sandbox container (read-only commands only): PID 1 is the service itself (`init: false`, so `/proc/1/cmdline` is
  the dotnet process, not docker-init); there is no `/run/podman` and no engine socket (the default file mounts none); `/dev/kvm`
  is present; the process is non-dumpable.
- A real chat turn that runs a command in a new workspace works, and so does a command that uses the network (egress over
  vsock). Check a second command in the same workspace (the machine persists) and that a file written in the first is there.
- The sandbox's own SocketMode change reaches the container backend at this deploy: if you keep any container workspace,
  smoke a networked `run_command` there too.
- If any hardening check fails, stop and report. Do not loosen the seccomp, landlock, read-only or capability settings to
  make it pass.

## Host hygiene

Do the "is a build running" check and any prune as separate commands (a race happened once). Old hash-named
`meshstead-sandbox-runtime:test-*` tags and `~/remote-tests/*` folders are ours to remove by exact name; a tag named `:test`
(380 MB) is not ours. Never kill processes there.
