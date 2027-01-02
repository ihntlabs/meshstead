# Production Deployment, Upgrades & Rollback Guide

This guide covers running, upgrading, backing up, and rolling back a production Meshstead deployment with Docker Compose. Never print `deploy/.env` or any token, key, or password in logs or terminal output.

For local or trusted-LAN quickstarts, see [`deploy/compose.quickstart.yaml`](../deploy/compose.quickstart.yaml) in [README.md](../README.md). For initial hardened setup (HTTPS, `/etc/meshstead/keys`, and KVM microVMs), see [docs/hardened-deployment.md](hardened-deployment.md).

---

## Layout & Services

- **Compose project:** `deploy/` (`postgres` on `pgvector` `pg17`, `core`, `sandbox`). HTTP listens on `localhost:8780` by default. Keep `deploy/.env`, `deploy/.env.bak-*`, and `backups/` outside any destructive sync so they survive every upgrade.
- **Sandbox tiers:**
  - **MicroVM** *(default on Linux `x86_64` when `/dev/kvm` is usable)*: `compose.microvm.yaml` runs each workspace inside a Cloud Hypervisor microVM (`Sandbox__Backend=auto`).
  - **Container** *(automatic fallback without `/dev/kvm`, or `Sandbox__Backend=container`)*: isolates workspaces inside the unprivileged `sandbox` container.
- **Nightly backup:** run `mkdir -p /path/to/meshstead/backups` first so log redirection works on night one, then schedule `15 3 * * *  /path/to/meshstead/deploy/backup.sh >> /path/to/meshstead/backups/backup.log 2>&1` (for quickstart installs, use `./deploy/backup.sh --quickstart`; see [Quickstart Backups & Restore](hardened-deployment.md#quickstart-backups--restore)).
- **External reverse proxy:** If TLS terminates on an upstream proxy (such as Traefik, nginx, or Caddy on another host), set `Meshstead__Proxy__KnownProxies__0` in `deploy/.env` to the proxy's IP address so forwarded headers and per-IP password rate limits work accurately.

---

## Upgrade Routine

Run Compose commands from `deploy/` (or pass `--project-directory deploy` so `deploy/.env` and its `COMPOSE_FILE` list are loaded). Stop and roll back on any unexpected error.

1. **Pre-flight & backups:**
   Check available disk space (`df -h`), stop `core` and `sandbox` (leaving `postgres` running) so SQLite `app-dbs` and active workspaces are quiet on disk, then back up the database, Data Protection key ring, and shared artifacts:
   ```bash
   docker compose --project-directory deploy stop core sandbox
   ./deploy/backup.sh
   ```
   `deploy/backup.sh` writes `meshstead-<date>.dump`, `meshstead-keys-<date>.tar.gz`, and `meshstead-artifacts-<date>.tar.gz` (including published app bundles, uploaded app files, and per-app SQLite `app-dbs`) into `backups/`, and intentionally never includes `/etc/meshstead/keys/kek`. Online cron runs are MVCC-consistent for PostgreSQL and best-effort for live SQLite `app-dbs` and active workspaces.

2. **Tag rollback images:**
   ```bash
   docker tag meshstead:local meshstead:<OLD>
   docker tag meshstead-sandbox:local meshstead-sandbox:<OLD>
   docker tag meshstead-guest-root:local meshstead-guest-root:<OLD> 2>/dev/null || true
   docker tag meshstead-sandbox-runtime:local meshstead-sandbox-runtime:<OLD> 2>/dev/null || true
   ```

3. **Update code / images:**
   - **From a git checkout:**
     ```bash
     git pull --ff-only
     sudo deploy/setup.sh
     ```
   - **Or pull prebuilt images (when using registry tags):**
     ```bash
     docker compose --project-directory deploy pull
     ```

4. **Restart services & verify:**
   ```bash
   docker compose --project-directory deploy up -d
   ```
   Wait for `core` to report healthy and run the smoke checks below.

*(Tip: if deploying from an archive on an air-gapped or CI-built host without a git checkout on the server, extract into a staging directory and `rsync -a --delete --exclude=/backups --exclude=/deploy/.env --exclude='/deploy/.env.bak-*'` before running `deploy/setup.sh` and `docker compose up -d`.)*

---

## Smoke Checks

- `/health` returns `200` (`ok`) and `/` returns `200`.
- Protected routes (`/api/rooms`, `/api/jobs`) return `401` when unauthenticated (not `404`).
- `0` unexpected container restarts across `postgres`, `core`, and `sandbox`.
- `0` rows in `wolverine_dead_letters`; `wolverine-recurring-timer:///jobs-tick` is running; existing row counts are intact.
- Core logs show no unexpected errors (the Npgsql `libgssapi_krb5.so.2` probe line is harmless).
- If using MicroVMs, verify `/dev/kvm` is present in `sandbox` and **Admin → Workspace & Network** reports `Isolation: microVM`.

---

## Rollback

Restore the pre-upgrade database dump and key/artifact archives while `core` is stopped (see [docs/hardened-deployment.md](hardened-deployment.md#backups--upgrades)), re-tag `meshstead:<OLD>` (plus `meshstead-sandbox`, `meshstead-sandbox-runtime`, and `meshstead-guest-root` if present) back to `:local`, and run:

```bash
docker compose --project-directory deploy up -d
```

---

## Decommissioning an Instance

Meshstead runs one organization per self-hosted instance. When permanently retiring an install or erasing all organization data (volumes, host sandbox disks, S3 buckets, external memory banks, remote workspace roots, and `/etc/meshstead/keys/kek`), follow [Destroying an Instance (Organization Erasure)](hardened-deployment.md#destroying-an-instance-organization-erasure).
