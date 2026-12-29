# Operations, Backups & Rollback

This guide covers day-2 operations for a production Meshstead stack deployed from `deploy/` (see [Hardened Production Deployment](/deploy/hardened) for initial setup).

Never print `deploy/.env`, tokens, keys, or passwords in logs or terminal output.

## Services & layout

- **Compose project:** `deploy/` (`postgres` on `pgvector/pgvector:pg17`, `core`, `sandbox`). Default HTTP port: `localhost:8780`.
- **Keep outside destructive syncs:** `deploy/.env`, `deploy/.env.bak-*`, and `backups/`.
- **Nightly backup cron:**

```text
15 3 * * *  /path/to/meshstead/deploy/backup.sh >> /path/to/meshstead/backups/backup.log 2>&1
```

## Backups

Run `deploy/backup.sh` to archive the database, Data Protection key ring (`/data/keys`), and shared artifacts (`/data/artifacts`):

```bash
./deploy/backup.sh
```

`backup.sh` writes `meshstead-<date>.dump`, `meshstead-keys-<date>.tar.gz`, and `meshstead-artifacts-<date>.tar.gz` (retained for `MESHSTEAD_BACKUP_DAYS`, default `14`, with optional off-box `rsync` via `MESHSTEAD_BACKUP_OFFBOX`). It intentionally **never** includes `/etc/meshstead/keys/kek`.

### Restoring `core` & PostgreSQL

```bash
cd deploy
docker compose stop core
sudo ./keys.sh restore
docker compose exec -T postgres sh -c 'pg_restore -U "$POSTGRES_USER" -d "$POSTGRES_DB" --clean' < ../backups/meshstead-<date>.dump
docker compose run --rm --no-deps -T --entrypoint tar core -C /data -xzf - < ../backups/meshstead-keys-<date>.tar.gz
docker compose run --rm --no-deps -T --entrypoint tar core -C /data -xzf - < ../backups/meshstead-artifacts-<date>.tar.gz
docker compose start core
```

### MicroVM workspace backups

Under `compose.microvm.yaml`, `sandbox` backs up each workspace's `/workspace` disk nightly at `MESHSTEAD_WORKSPACE_BACKUP_HOUR:30` (default `03:30` host time) into `$MESHSTEAD_SANDBOX_DIR/vm/backups/YYYY-MM-DD/<id16>.img.zst` with zstd and hardlink deduplication across unchanged nights.

Restore a single microVM disk:

```bash
uid=10002 gid=10002
vm=/var/lib/meshstead/sandbox/vm
disk=$vm/k/<id16>/disks
as_sandbox() { sudo setpriv --reuid=$uid --regid=$gid --clear-groups "$@"; }

docker compose --project-directory deploy stop sandbox
as_sandbox rm -f $disk/workspace.img.restore
as_sandbox zstd -d --sparse -o $disk/workspace.img.restore $vm/backups/<night>/<id16>.img.zst \
  && as_sandbox sync $disk/workspace.img.restore \
  && as_sandbox mv $disk/workspace.img.restore $disk/workspace.img
docker compose --project-directory deploy up -d sandbox
```

## Upgrade routine

1. **Pre-flight & backup:** check disk space (`df -h`) and run `./deploy/backup.sh`.
2. **Tag rollback images:**

```bash
docker tag meshstead:local meshstead:<OLD>
docker tag meshstead-sandbox:local meshstead-sandbox:<OLD>
docker tag meshstead-guest-root:local meshstead-guest-root:<OLD> 2>/dev/null || true
docker tag meshstead-sandbox-runtime:local meshstead-sandbox-runtime:<OLD> 2>/dev/null || true
```

3. **Update code or images:**

```bash
git pull --ff-only
sudo deploy/setup.sh
```

*(Or `docker compose --project-directory deploy pull` when running prebuilt registry tags.)*

4. **Restart and verify:**

```bash
docker compose --project-directory deploy up -d
```

`core` includes `TurnDrainCoordinator` so in-flight agent turns drain gracefully on shutdown.

## Post-upgrade smoke checks

- `/health` returns `200` (`ok`) and `/` returns `200`.
- Protected routes (`/api/rooms`, `/api/jobs`) return `401` when unauthenticated (not `404`).
- `0` unexpected container restarts across `postgres`, `core`, and `sandbox`.
- `0` rows in `wolverine_dead_letters`; `wolverine-recurring-timer:///jobs-tick` is running.
- On MicroVM hosts, verify `/dev/kvm` is present in `sandbox` and **Admin → Infrastructure & Safety** reports `Isolation: microVM`.

## Rollback

Restore the pre-upgrade database dump and key/artifact archives while `core` is stopped, re-tag `meshstead:<OLD>` (plus `meshstead-sandbox`, `meshstead-sandbox-runtime`, and `meshstead-guest-root` if present) back to `:local`, and run:

```bash
docker compose --project-directory deploy up -d
```

## Destroying an Instance (Organization Erasure)

Meshstead runs one organization per self-hosted instance. To erase an entire organization and decommission an install, tear down external integrations, volumes, backups, and host keys in order:

1. **Revoke external ingress and upstream credentials first:** delete Telegram, Slack, Discord, and bridge webhooks, remove OAuth or OIDC client registrations at your identity provider, and revoke LLM, search, voice, image, and MCP API keys at upstream providers.
2. **Stop containers and remove volumes and sandbox state:**
   - Production `deploy/` stack (`pg-data`, `core-data`, optional `caddy-data` and `caddy-config` when `compose.https.yaml` is active, and `/var/lib/meshstead/sandbox`):
     ```bash
     docker compose --project-directory deploy down -v --remove-orphans
     sudo rm -rf "${MESHSTEAD_SANDBOX_DIR:-/var/lib/meshstead/sandbox}"
     ```
   - Quickstart stack (`pg-data`, `core-data`, `sandbox-data`, `quickstart-secrets`):
     ```bash
     docker compose -f deploy/compose.quickstart.yaml down -v --remove-orphans
     ```
3. **Purge S3 object storage and backup archives:** if `Meshstead__Artifacts__S3__*` is configured, empty and delete the bucket or prefix (including versioned objects and delete markers), delete `deploy/backup.sh` archives in `$MESHSTEAD_BACKUP_DIR` (default `<repo>/backups/`) plus any `MESHSTEAD_BACKUP_OFFBOX` copies, and delete any `deploy/backup-workspaces.sh` workspace volume archives under `$MESHSTEAD_WORKSPACE_BACKUP_DIR` (default `~meshstead-sandbox/backups/meshstead-ws-*`).
4. **Purge external memory banks:** if Hindsight or an MCP memory provider was configured, delete every `org:<orgId>:*` bank (or `<bankPrefix>:org:<orgId>:*` when `BankPrefix` was set) on the external memory server, or remove its dedicated volume.
5. **Unpair remote `meshstead-node` daemons and SSH workspace roots:** stop `meshstead-node` on paired hosts and remove local `--clone` or worktree directories and remote SSH `RootPath` folders if they contain organization files you do not intend to keep.
6. **Destroy host secrets (cryptographic erasure):** shred or delete `/etc/meshstead/keys/kek` (`$MESHSTEAD_KEY_DIR/kek`), `deploy/.env`, and `deploy/.env.bak-*`. Destroying `/etc/meshstead/keys/kek` renders any residual `SecretBlob` ciphertext unrecoverable:
   ```bash
   sudo shred -u /etc/meshstead/keys/kek 2>/dev/null || sudo rm -f /etc/meshstead/keys/kek
   shred -u deploy/.env deploy/.env.bak-* 2>/dev/null || rm -f deploy/.env deploy/.env.bak-*
   ```

## PostgreSQL Storage Monitoring & Autovacuum Tuning

Check PostgreSQL growth from **Admin -> Infrastructure -> Sandbox** (backed by `GET /api/admin/storage`). The card reports total database size, measured user-table size, table count, and the largest tables with data/index size, live rows, dead rows, and `last_autovacuum`.

Default PostgreSQL autovacuum settings work fine for small homelab installs. On larger or busier instances where dead tuples accumulate on queue and retention-swept tables, set `search_path` to your Meshstead schema (`meshstead` by default, matching `Meshstead:Database:Schema`) and apply tighter per-table settings:

```sql
SET search_path TO meshstead;

ALTER TABLE wolverine_incoming_envelopes SET (
  autovacuum_vacuum_scale_factor = 0.01,
  autovacuum_vacuum_threshold = 50,
  autovacuum_analyze_scale_factor = 0.01,
  autovacuum_analyze_threshold = 50
);
ALTER TABLE wolverine_outgoing_envelopes SET (
  autovacuum_vacuum_scale_factor = 0.01,
  autovacuum_vacuum_threshold = 50,
  autovacuum_analyze_scale_factor = 0.01,
  autovacuum_analyze_threshold = 50
);
ALTER TABLE wolverine_scheduled_envelopes SET (
  autovacuum_vacuum_scale_factor = 0.02,
  autovacuum_vacuum_threshold = 50,
  autovacuum_analyze_scale_factor = 0.02,
  autovacuum_analyze_threshold = 50
);
ALTER TABLE mt_doc_turnleaserecord SET (
  autovacuum_vacuum_scale_factor = 0.02,
  autovacuum_vacuum_threshold = 50,
  autovacuum_analyze_scale_factor = 0.02,
  autovacuum_analyze_threshold = 50
);
ALTER TABLE mt_doc_delivery SET (
  autovacuum_vacuum_scale_factor = 0.05,
  autovacuum_vacuum_threshold = 200,
  autovacuum_analyze_scale_factor = 0.02,
  autovacuum_analyze_threshold = 200
);
ALTER TABLE mt_doc_artifact SET (
  autovacuum_vacuum_scale_factor = 0.05,
  autovacuum_vacuum_threshold = 100,
  autovacuum_analyze_scale_factor = 0.02,
  autovacuum_analyze_threshold = 100
);
ALTER TABLE mt_doc_providercallrecord SET (
  autovacuum_vacuum_scale_factor = 0.05,
  autovacuum_vacuum_threshold = 500,
  autovacuum_analyze_scale_factor = 0.02,
  autovacuum_analyze_threshold = 500
);
ALTER TABLE mt_doc_turnsteprecord SET (
  autovacuum_vacuum_scale_factor = 0.05,
  autovacuum_vacuum_threshold = 500,
  autovacuum_analyze_scale_factor = 0.02,
  autovacuum_analyze_threshold = 500
);
ALTER TABLE mt_events SET (
  autovacuum_vacuum_scale_factor = 0.05,
  autovacuum_vacuum_threshold = 1000,
  autovacuum_analyze_scale_factor = 0.02,
  autovacuum_analyze_threshold = 1000
);
```

See `docs/hardened-deployment.md` for additional tuning notes if `n_dead_tup` stays elevated after a few days.
