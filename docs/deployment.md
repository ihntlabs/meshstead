# Deployment Reference (APPSVR2)

Deploys of reviewed work to APPSVR2 are authorized by the owner. Never print `deploy/.env` or any token, key, or password.

## Live Install

- **Host:** APPSVR2, `jeff@10.0.0.11` (24 cores, 28 GB, Ubuntu, Docker with Compose). It is also the owner's development machine and runs unrelated containers (`atlas-*`, `ccs-dev-*`, `nine-router`, `beefy*`) — do not touch them.
- **Tree:** `/srv/porchlight` = a `git archive` of one commit plus a `REVISION` file (the short SHA). `deploy/.env`, `deploy/.env.bak-*`, and `backups/` live inside it and must survive every sync. HTTP on `localhost:8780`.
- **Compose project:** `porchlight` in `/srv/porchlight/deploy`: `postgres` (`pgvector` `pg17`), `core` (`meshstead:local`), `sandbox` (`meshstead-sandbox:local`).
- **Sandbox:** microVM backend (`cloud-hypervisor` over `/dev/kvm`). Data folder `MESHSTEAD_SANDBOX_DIR` (legacy name `MESHSTEAD_EGRESS_DIR`, mode `0700`) holds sockets and `vm/`. `/dev/kvm` is `root:kvm` mode `660` with an ACL; `jeff` is not in the `kvm` group and must not be added.
- **Test account:** `meshstead-vmtest` (`kvm` group, linger, one restricted key) runs the microVM tests with real KVM via `.superpowers/remote-test-vm.sh`.
- **Nightly backup:** `15 3 * * *  /srv/porchlight/deploy/backup.sh` (log `/srv/porchlight/backups/backup.log`).
- **Proxy:** Traefik on `10.0.0.56` terminates TLS and reaches `core` from that address (`Meshstead__Proxy__KnownProxies__0` in `deploy/.env`). Keep it set so forwarded headers and per-IP password rate limits work correctly.

## Deploy Routine

Run every Compose command from `/srv/porchlight/deploy` with `--project-directory /srv/porchlight/deploy`. Stop and roll back on any surprise.

0. **Disk and gate:** Check `df -h /` on APPSVR2 (clean old `~/remote-tests/*` if above ~75%). Run all test suites (`Sandbox.Tests`, `Sandbox.MicroVm.Tests`, `Core.Tests`, `Web.Tests`, Vue `typecheck`, Vue `test`) sequentially in the foreground.
1. **Stage:**
   ```bash
   git archive --format=tar <FULLSHA> | ssh jeff@10.0.0.11 'rm -rf ~/deploy-stage && mkdir ~/deploy-stage && tar -x -C ~/deploy-stage'
   ```
2. **Dry run:**
   ```bash
   rsync -a --delete -n -i --exclude=/backups --exclude=/deploy/.env --exclude='/deploy/.env.bak-*' ~/deploy-stage/ /srv/porchlight/
   ```
   Review every `*deleting` line. Only moved/deleted source files and `REVISION` should appear.
3. **Safety net:**
   - Tag rollback images: `docker tag meshstead:local meshstead:<OLD>`, `meshstead-sandbox:local`, `meshstead-guest-root:local`, `meshstead-sandbox-runtime:local`.
   - Copy tree: `cp -a /srv/porchlight ~/rollback/porchlight-<OLD>`.
   - Dump DB (with `umask 077`):
     ```bash
     docker compose exec -T postgres sh -c 'pg_dump -U "$POSTGRES_USER" -d "$POSTGRES_DB" -Fc' > /srv/porchlight/backups/meshstead-pre-<NEW>.dump
     docker compose exec -T postgres pg_restore -l < /srv/porchlight/backups/meshstead-pre-<NEW>.dump | wc -l
     ```
4. **Sync and build:**
   - Run the `rsync` without `-n`, write `REVISION` (`printf <shortsha> > /srv/porchlight/REVISION`).
   - Build detached:
     ```bash
     nohup sh -c "docker compose build core sandbox > ~/deploy-build-<NEW>.log 2>&1; echo BUILD_EXIT=\$? >> ~/deploy-build-<NEW>.log" &
     ```
   - Wait for `BUILD_EXIT=0`, then run `sudo /srv/porchlight/deploy/setup.sh` (rebuilds runtime/guest/root images and updates `.env` only where unset). Confirm `root.img` is updated.
5. **Up:** `docker compose up -d`, wait for `core` healthy, and verify the smoke checks below.
6. **Clean up:** Remove `~/deploy-stage` and update `docs/roadmap.md`.

## Smoke Checks

- `/` returns `200`, `/healthz` returns `200`.
- Protected routes (`/api/rooms`, `/api/jobs`, and any new routes) return `401` (not `404`).
- `0` container restarts across `postgres`, `core`, `sandbox`.
- `0` rows in `wolverine_dead_letters`; `wolverine-recurring-timer:///jobs-tick` started; existing row counts intact.
- Core log has no errors (the Npgsql `libgssapi_krb5.so.2` probe line is harmless).
- Sandbox `/proc/1/status` reports `Seccomp: 2`, PID 1 is `dotnet`, `/dev/kvm` is present, and `Isolation: microVM` checks pass.

## Rollback

Restore `~/rollback/porchlight-<OLD>` over `/srv/porchlight` (preserving `.env`, `.env.bak-*`, and `backups/`), re-tag `meshstead:<OLD>` (plus sandbox, runtime, and guest-root) to `:local`, and run `docker compose --project-directory /srv/porchlight/deploy up -d`.

## Host Hygiene

Check whether a build is running before pruning anything. Old `meshstead-sandbox-runtime:test-*` tags and `~/remote-tests/*` folders may be removed by exact name; never remove `:test` (unrelated) and never kill host processes.
