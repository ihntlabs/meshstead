# Production Deployment & Rollback Guide

This guide covers deploying Meshstead from a clean source archive to a Linux host using Docker Compose, along with pre-deploy backups, smoke checks, and rollback. Never print `deploy/.env` or any token, key, or password in logs or terminal output.

## Layout & Services

- **Install directory:** `/srv/meshstead` (a `git archive` of a reviewed commit plus a `REVISION` file containing the short SHA). Keep `deploy/.env`, `deploy/.env.bak-*`, and `backups/` outside any destructive sync so they survive every upgrade.
- **Compose project:** `meshstead` in `/srv/meshstead/deploy`: `postgres` (`pgvector` `pg17`), `core` (`meshstead:local`), `sandbox` (`meshstead-sandbox:local`). HTTP listens on `localhost:8780` by default.
- **Sandbox:**
  - Default **Container** tier works on any Docker/Podman host.
  - Optional **MicroVM** tier (`compose.microvm.yaml`) uses `cloud-hypervisor` over `/dev/kvm`. The data folder `MESHSTEAD_SANDBOX_DIR` (mode `0700`) holds per-workspace sockets and `vm/`.
- **Nightly backup:** `15 3 * * *  /srv/meshstead/deploy/backup.sh >> /srv/meshstead/backups/backup.log 2>&1`
- **Reverse proxy:** If TLS terminates on an upstream proxy (such as Traefik or Caddy on another host), set `Meshstead__Proxy__KnownProxies__0` in `deploy/.env` to the proxy's IP address so forwarded headers and per-IP password rate limits work accurately.

## Deploy Routine

Run every Compose command from `/srv/meshstead/deploy` (or pass `--project-directory /srv/meshstead/deploy`). Stop and roll back on any unexpected error.

0. **Pre-flight & tests:** Check available disk space (`df -h /`) on the target host. Run the test suites (`Meshstead.Sandbox.Tests`, `Meshstead.Core.Tests`, `Meshstead.Web.Tests`, frontend typecheck, and Vitest) before staging a release.
1. **Stage:**
   ```bash
   git archive --format=tar <FULLSHA> | ssh <user>@<host> 'rm -rf ~/deploy-stage && mkdir ~/deploy-stage && tar -x -C ~/deploy-stage'
   ```
2. **Dry run:**
   ```bash
   rsync -a --delete -n -i --exclude=/backups --exclude=/deploy/.env --exclude='/deploy/.env.bak-*' ~/deploy-stage/ /srv/meshstead/
   ```
   Review every `*deleting` line. Only moved/deleted source files and `REVISION` should appear.
3. **Safety net:**
   - Tag rollback images:
     ```bash
     docker tag meshstead:local meshstead:<OLD>
     docker tag meshstead-sandbox:local meshstead-sandbox:<OLD>
     docker tag meshstead-guest-root:local meshstead-guest-root:<OLD> 2>/dev/null || true
     docker tag meshstead-sandbox-runtime:local meshstead-sandbox-runtime:<OLD> 2>/dev/null || true
     ```
   - Copy the current tree: `cp -a /srv/meshstead ~/rollback/meshstead-<OLD>`.
   - Dump the database (with `umask 077`):
     ```bash
     docker compose exec -T postgres sh -c 'pg_dump -U "$POSTGRES_USER" -d "$POSTGRES_DB" -Fc' > /srv/meshstead/backups/meshstead-pre-<NEW>.dump
     docker compose exec -T postgres pg_restore -l < /srv/meshstead/backups/meshstead-pre-<NEW>.dump | wc -l
     ```
4. **Sync and build:**
   - Run the `rsync` without `-n` and write `REVISION` (`printf <shortsha> > /srv/meshstead/REVISION`).
   - Build images:
     ```bash
     docker compose build core sandbox
     ```
   - If using the MicroVM tier, run `sudo /srv/meshstead/deploy/setup.sh` to rebuild runtime/guest/root images and update `.env` only where unset.
5. **Start:** `docker compose up -d`, wait for `core` to report healthy, and run the smoke checks below.
6. **Clean up:** Remove `~/deploy-stage`.

## Smoke Checks

- `/` returns `200`, `/healthz` returns `200`.
- Protected routes (`/api/rooms`, `/api/jobs`) return `401` when unauthenticated (not `404`).
- `0` container restarts across `postgres`, `core`, and `sandbox`.
- `0` rows in `wolverine_dead_letters`; `wolverine-recurring-timer:///jobs-tick` is running; existing row counts are intact.
- Core logs show no unexpected errors (the Npgsql `libgssapi_krb5.so.2` probe line is harmless).
- If using MicroVMs, verify `/dev/kvm` is present in `sandbox` and `Admin -> Sandbox` reports `Isolation: microVM`.

## Rollback

Restore `~/rollback/meshstead-<OLD>` over `/srv/meshstead` (preserving `deploy/.env`, `deploy/.env.bak-*`, and `backups/`), re-tag `meshstead:<OLD>` (plus `meshstead-sandbox`, `meshstead-sandbox-runtime`, and `meshstead-guest-root` if present) back to `:local`, and run:

```bash
docker compose --project-directory /srv/meshstead/deploy up -d
```
