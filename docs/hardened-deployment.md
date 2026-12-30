# Hardened Deployment (HTTPS, External Keys & MicroVMs)

For personal or trusted-LAN quickstarts, see the single-command [`deploy/compose.quickstart.yaml`](../deploy/compose.quickstart.yaml) in [README.md](../README.md).

This guide covers internet-facing and multi-user deployments using `deploy/compose.yaml` together with `deploy/setup.sh`, external host key custody (`deploy/keys.sh`), automatic Caddy HTTPS (`deploy/compose.https.yaml`), and optional Cloud Hypervisor KVM microVMs (`deploy/compose.microvm.yaml`).

---

## Requirements

A Linux `x86_64` host with:

- **Docker Engine** with Compose v2 (`docker compose version`), or **rootful Podman** with `/var/run/docker.sock` linked (`podman-docker`) and `podman-restart.service` enabled.
- `git`, `openssl`, `setpriv` (`util-linux`), and `ss` (`iproute2`).
- **KVM (`/dev/kvm`)** owned by a non-root group (such as `kvm`) for per-workspace Cloud Hypervisor microVMs. Without `/dev/kvm`, `Sandbox__Backend=auto` falls back to in-sandbox container workspaces unless `compose.microvm.yaml` is explicitly required.
- **HTTPS** for any non-localhost address (required by WebAuthn/passkeys).

---

## Install with `deploy/setup.sh`

```bash
git clone https://github.com/ihntlabs/meshstead.git && cd meshstead
sudo deploy/setup.sh --domain meshstead.example.org
cd deploy && docker compose up -d
```

Common flags for `deploy/setup.sh`:

- `--url https://<address>` — explicit public URL (`Meshstead__PublicUrl`). Only `http://localhost` may use plain HTTP.
- `--domain <name>` — adds `compose.https.yaml` with Caddy on ports 80 and 443 and sets `Meshstead__Proxy__KnownProxies__0` to Caddy's fixed IP (`172.30.80.2`).
- `--preview-domain <name>` — dedicated single-host domain for live workspace previews through Caddy (requires `--domain`, uses `Caddyfile.preview`).
- `--engine docker|podman` — choose container engine explicitly.
- `--from <folder>` — supply `cloud-hypervisor` and `vmlinux` from a local directory (`deploy/vm/fetch.sh`).
- `--no-build` — generate `.env`, keys, and directories without building images.

First-run verification:

```bash
curl -s http://localhost:8780/health   # -> ok
docker compose --project-directory deploy logs core | grep "set up Meshstead"
```

To re-print an unconsumed setup link:

```bash
docker compose --project-directory deploy exec core dotnet Meshstead.Web.dll setup-link
```

> [!IMPORTANT]
> Always run Compose from `deploy/` or pass `--project-directory deploy` so `deploy/.env` and its `COMPOSE_FILE` list (`compose.yaml`, `compose.microvm.yaml`, `compose.https.yaml`) are loaded. Passing `-f deploy/compose.yaml` directly ignores `COMPOSE_FILE`.

---

## Strict Mode & Public URL

In hardened deployments (`deploy/compose.yaml`), `Meshstead:PublicUrl` is required unless `Meshstead:Quickstart=true` or `Meshstead:Strict=false`. You can also enforce strict startup validation explicitly even if quickstart flags are present by setting:

```bash
Meshstead__Strict=true
```

When `Meshstead__PublicUrl` is set, non-localhost `http://` URLs are always refused. `Meshstead:Passkeys:ServerDomain` overrides the passkey RP ID independently if migrating domains.

Behind an external reverse proxy (Traefik, nginx, Caddy on another host), run `setup.sh --url https://<your-host>`, forward to port `8780`, and set `Meshstead__Proxy__KnownProxies__0` in `deploy/.env` to the proxy's source IP so `X-Forwarded-*` headers and per-IP password rate limits work correctly. `deploy/traefik-meshstead.yml` provides a sample Traefik file-provider route.

---

## Secrets Key Custody (`deploy/keys.sh`)

User service-connection tokens and secrets are envelope-encrypted: each secret has its own data key wrapped by a 256-bit key-encryption key (`kek`).

In `deploy/compose.yaml`, `/etc/meshstead/keys` on the host is mounted read-only at `/run/meshstead-keys`, **outside** the `/data` volume and backups:

```bash
sudo deploy/keys.sh init      # generates /etc/meshstead/keys/kek (0400, uid 1654) and prints the recovery key once
docker compose --project-directory deploy restart core
```

Store the printed 14-group recovery key in a password manager, never alongside backups. On a new host:

```bash
sudo deploy/keys.sh restore   # reads recovery key from stdin; --replace keeps old kek as kek.replaced
```

Core loads `/run/meshstead-keys/kek` once at startup and refuses keys that are missing, not 32 bytes, readable by group/other, or inside `/data` (when `Meshstead:Secrets:KeyDir` or `/run/meshstead-keys` is configured/mounted).

---

## Connector Egress Floor (`MESHSTEAD_HOST_ADDRESSES`)

`web_fetch` and the workspace egress gate always block loopback, link-local, and cloud metadata ranges. `Meshstead__Egress__FloorFromInterfaces=true` adds the container's own bridge subnets, and `MESHSTEAD_HOST_ADDRESSES` (populated by `setup.sh` from `hostname -I`) blocks the host machine's own IPv4/IPv6 addresses by name.

---

## Backups & Upgrades

Back up the database, Data Protection key ring (`/data/keys`), and shared artifacts (`/data/artifacts`, including published app bundles, uploaded app files, and per-app SQLite `app-dbs`) before upgrading. Stop `core` and `sandbox` (leaving `postgres` running) so SQLite `app-dbs` and active workspaces are quiet on disk:

```bash
docker compose --project-directory deploy stop core sandbox
./deploy/backup.sh
git pull
sudo deploy/setup.sh
docker compose --project-directory deploy up -d
```

`deploy/backup.sh` creates mode `0600` archives `meshstead-<date>.dump`, `meshstead-keys-<date>.tar.gz`, and `meshstead-artifacts-<date>.tar.gz` (retained for `MESHSTEAD_BACKUP_DAYS`, default `14`; optional off-box `rsync` via `MESHSTEAD_BACKUP_OFFBOX`). It intentionally never includes `/etc/meshstead/keys/kek`. Before adding a nightly cron entry, run `mkdir -p /path/to/meshstead/backups` so log redirection succeeds on night one.

Online cron backups take an MVCC-consistent PostgreSQL snapshot, while live per-app SQLite `app-dbs` and active workspace files are best-effort. Note that `deploy/backup-workspaces.sh` covers only legacy per-workspace Podman volumes (`meshstead-ws-p-*` and `meshstead-ws-r-*`), not quickstart `sandbox-data` or hardened microVM disks.

To restore a hardened stack (in-place rollback or fresh empty volumes), run from `deploy/` with the same environment overrides (`COMPOSE_PROJECT_NAME`, `MESHSTEAD_DB`, `MESHSTEAD_DB_USER`, `POSTGRES_PASSWORD`, `MESHSTEAD_PORT`) used when starting the stack. Replace `docker compose` with `podman compose` if running Podman without `docker`:

```bash
cd deploy
docker compose up -d --wait postgres
docker compose stop core sandbox
sudo ./keys.sh restore
docker compose exec -T postgres sh -c \
  'pg_restore -U "$POSTGRES_USER" -d "$POSTGRES_DB" --clean --if-exists --single-transaction' < ../backups/meshstead-<date>.dump
docker compose run --rm --no-deps -T --entrypoint sh core -c '
  set -eu; rm -rf /data/.restore-keys /data/.old-keys; mkdir -m 0700 /data/.restore-keys
  if ! tar -C /data/.restore-keys -xzf - || [ ! -d /data/.restore-keys/keys ]; then rm -rf /data/.restore-keys; exit 1; fi
  [ ! -e /data/keys ] || mv /data/keys /data/.old-keys
  mv /data/.restore-keys/keys /data/keys
  rm -rf /data/.old-keys /data/.restore-keys /data/setup-token
' < ../backups/meshstead-keys-<date>.tar.gz
docker compose run --rm --no-deps -T --entrypoint sh core -c '
  set -eu; rm -rf /data/.restore-artifacts /data/.old-artifacts; mkdir -m 0700 /data/.restore-artifacts
  if ! tar -C /data/.restore-artifacts -xzf - || [ ! -d /data/.restore-artifacts/artifacts ]; then rm -rf /data/.restore-artifacts; exit 1; fi
  [ ! -e /data/artifacts ] || mv /data/artifacts /data/.old-artifacts
  mv /data/.restore-artifacts/artifacts /data/artifacts
  rm -rf /data/.old-artifacts /data/.restore-artifacts /data/knowledge-git
' < ../backups/meshstead-artifacts-<date>.tar.gz
docker compose up -d
```

Hardened restores keep `keys` scoped strictly to `/data/keys` and restore the host master key via `sudo ./keys.sh restore`. Each `.tar.gz` step extracts into a same-volume staging directory and verifies the expected root folder before moving the live directory aside and swapping the new tree into place, so a corrupt or mismatched archive leaves existing data intact.

### MicroVM Workspace Backups

When running `compose.microvm.yaml`, `sandbox` automatically backs up each workspace's `/workspace` disk nightly at `MESHSTEAD_WORKSPACE_BACKUP_HOUR:30` (default `03:30` host time from `/etc/localtime`) into `$MESHSTEAD_SANDBOX_DIR/vm/backups/YYYY-MM-DD/<id16>.img.zst` with zstd + hardlink deduplication across unchanged nights.

To restore a microVM workspace disk:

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

### Quickstart Backups & Restore

Run `deploy/backup.sh --quickstart` against `deploy/compose.quickstart.yaml`:

```bash
./deploy/backup.sh --quickstart
```

Bare `./deploy/backup.sh` also detects an initialized quickstart stack when `deploy/.env` is absent, and exits `2` if hardened state exists without `deploy/.env`, if both modes coexist, or if no stack is initialized.

Quickstart mode writes four mode `0600` archives to `backups/` (kept `MESHSTEAD_BACKUP_DAYS` days, default `14`, optional `MESHSTEAD_BACKUP_OFFBOX` `rsync`):

- `meshstead-<date>.dump`: PostgreSQL database dump (`pg_dump -Fc`).
- `meshstead-keys-<date>.tar.gz`: `/data/keys` plus `/data/secrets` (when present; the auto-generated quickstart key-encryption key inside `core-data`, required to decrypt `SecretBlob` rows after restore).
- `meshstead-artifacts-<date>.tar.gz`: `/data/artifacts` (chat files, offloaded tool outputs, published app bundles, uploaded app files, and per-app SQLite `app-dbs`).
- `meshstead-workspaces-<date>.tar.gz`: persistent `p-` (personal), `r-` (shared room), and `m-` (org MCP stdio) workspaces from `/data/sandbox/workspaces/w`. Ephemeral `s-` scratch runs, top-level `.restoring.*` and `.old.*` swap directories, runtime egress sockets, and `workspaces/c` undo checkpoints are excluded.

`/data/knowledge-git` (re-cloned on next sync), `/data/setup-token`, and `quickstart-secrets` (internal RPC tokens regenerated on startup) are excluded on purpose.

Online cron runs are MVCC-consistent for PostgreSQL and best-effort for live SQLite `app-dbs` and active workspaces. For a consistent pre-upgrade or migration snapshot, stop `core` and `sandbox` (leaving `postgres` running) before running the script:

```bash
docker compose -f deploy/compose.quickstart.yaml stop core sandbox
./deploy/backup.sh --quickstart
docker compose -f deploy/compose.quickstart.yaml start core sandbox
```

For nightly cron, create `backups/` first so shell log redirection succeeds on night one:

```bash
mkdir -p /path/to/meshstead/backups
```

```text
15 3 * * *  /path/to/meshstead/deploy/backup.sh --quickstart >> /path/to/meshstead/backups/backup.log 2>&1
```

To restore a quickstart stack (in-place rollback or fresh empty volumes), run from the repository root with the same environment overrides (`COMPOSE_PROJECT_NAME`, `MESHSTEAD_DB`, `MESHSTEAD_DB_USER`, `POSTGRES_PASSWORD`, `MESHSTEAD_PORT`) used when starting the stack. Replace `docker compose` with `podman compose` if running Podman without `docker`:

```bash
docker compose -f deploy/compose.quickstart.yaml up -d --wait postgres
docker compose -f deploy/compose.quickstart.yaml stop core sandbox

docker compose -f deploy/compose.quickstart.yaml exec -T postgres sh -c \
  'pg_restore -U "$POSTGRES_USER" -d "$POSTGRES_DB" --clean --if-exists --single-transaction' < backups/meshstead-<date>.dump

docker compose -f deploy/compose.quickstart.yaml run --rm --no-deps -T --entrypoint sh core -c '
  set -eu; rm -rf /data/.restore-keys /data/.old-keys /data/.old-secrets; mkdir -m 0700 /data/.restore-keys
  if ! tar -C /data/.restore-keys -xzf - || [ ! -d /data/.restore-keys/keys ]; then rm -rf /data/.restore-keys; exit 1; fi
  [ ! -e /data/keys ] || mv /data/keys /data/.old-keys; [ ! -e /data/secrets ] || mv /data/secrets /data/.old-secrets
  mv /data/.restore-keys/keys /data/keys; [ ! -d /data/.restore-keys/secrets ] || mv /data/.restore-keys/secrets /data/secrets
  rm -rf /data/.old-keys /data/.old-secrets /data/.restore-keys /data/setup-token
' < backups/meshstead-keys-<date>.tar.gz

docker compose -f deploy/compose.quickstart.yaml run --rm --no-deps -T --entrypoint sh core -c '
  set -eu; rm -rf /data/.restore-artifacts /data/.old-artifacts; mkdir -m 0700 /data/.restore-artifacts
  if ! tar -C /data/.restore-artifacts -xzf - || [ ! -d /data/.restore-artifacts/artifacts ]; then rm -rf /data/.restore-artifacts; exit 1; fi
  [ ! -e /data/artifacts ] || mv /data/artifacts /data/.old-artifacts
  mv /data/.restore-artifacts/artifacts /data/artifacts
  rm -rf /data/.old-artifacts /data/.restore-artifacts /data/knowledge-git
' < backups/meshstead-artifacts-<date>.tar.gz

docker compose -f deploy/compose.quickstart.yaml run --rm --no-deps -T --entrypoint sh sandbox -c '
  set -eu; mkdir -m 0700 -p /data/sandbox/workspaces; rm -rf /data/sandbox/.restore-ws /data/sandbox/workspaces/.old-w; mkdir -m 0700 /data/sandbox/.restore-ws
  if ! tar -C /data/sandbox/.restore-ws -xzf - || [ ! -d /data/sandbox/.restore-ws/workspaces/w ]; then rm -rf /data/sandbox/.restore-ws; exit 1; fi
  [ ! -e /data/sandbox/workspaces/w ] || mv /data/sandbox/workspaces/w /data/sandbox/workspaces/.old-w
  mv /data/sandbox/.restore-ws/workspaces/w /data/sandbox/workspaces/w
  rm -rf /data/sandbox/workspaces/.old-w /data/sandbox/workspaces/c /data/sandbox/.restore-ws
' < backups/meshstead-workspaces-<date>.tar.gz

docker compose -f deploy/compose.quickstart.yaml up -d
```

Each `.tar.gz` step extracts into a `0700` staging directory on the target volume and checks its expected root folder before moving live directories aside and swapping the new tree in, so corrupt or wrong archives leave existing data intact. Once extraction succeeds, disposable post-backup `/data/setup-token`, `/data/knowledge-git`, and `/data/sandbox/workspaces/c` undo checkpoints are removed to match the restored database snapshot.

---

## Destroying an Instance (Organization Erasure)

Meshstead runs one organization per self-hosted instance. To erase an entire organization and decommission an install, destroy the host state and any external stores in the order below so webhooks stop delivering, upstream providers stop billing, and sealed secret ciphertexts in any residual backups become unrecoverable.

1. **Revoke external ingress and upstream credentials first:**
   - Remove Telegram, Slack, Discord, and custom HTTP bridge webhooks, and delete OAuth or OIDC client registrations at your identity provider.
   - Revoke LLM, web search, voice, image generation, and MCP API keys at their upstream providers so nothing can keep billing after teardown.
2. **Stop containers and remove Docker volumes and host sandbox state:**
   - On a `deploy/` install, bring down the stack with `-v` to delete `pg-data` (Marten documents, event streams, and ASP.NET Identity tables), `core-data` (`/data/keys`, `/data/artifacts`, app SQLite databases, and knowledge clones), and `caddy-data` / `caddy-config` if `compose.https.yaml` is active, then remove the host sandbox directory (`/var/lib/meshstead/sandbox` or `$MESHSTEAD_SANDBOX_DIR`, including `vm/` disks and `vm/backups/`):
     ```bash
     docker compose --project-directory deploy down -v --remove-orphans
     sudo rm -rf "${MESHSTEAD_SANDBOX_DIR:-/var/lib/meshstead/sandbox}"
     ```
   - On a quickstart install (`deploy/compose.quickstart.yaml`), remove the quickstart containers and named volumes (`pg-data`, `core-data`, `sandbox-data`, `quickstart-secrets`):
     ```bash
     docker compose -f deploy/compose.quickstart.yaml down -v --remove-orphans
     ```
3. **Purge S3 object storage and backup archives (if configured):**
   - If `Meshstead__Artifacts__S3__*` is configured, empty and delete the bucket or prefix, including object-versioning delete markers and noncurrent versions.
   - Delete `deploy/backup.sh` archives (`meshstead-*.dump`, `meshstead-keys-*.tar.gz`, `meshstead-artifacts-*.tar.gz`, `meshstead-workspaces-*.tar.gz`) in `$MESHSTEAD_BACKUP_DIR` (default `<repo>/backups/`), any off-host `MESHSTEAD_BACKUP_OFFBOX` copies, and any legacy `deploy/backup-workspaces.sh` volume archives under `$MESHSTEAD_WORKSPACE_BACKUP_DIR` (default `~meshstead-sandbox/backups/meshstead-ws-*`).
4. **Purge external memory banks (if configured):**
   - If Hindsight or an MCP memory server was connected, delete every `org:<orgId>:*` bank (or `<bankPrefix>:org:<orgId>:*` when `BankPrefix` was set) on the external memory server, or destroy its dedicated volume.
5. **Unpair remote `meshstead-node` daemons and SSH workspace roots:**
   - Stop `meshstead-node` services on paired machines and delete local `--clone` or worktree checkouts and remote SSH `RootPath` directories if those folders hold organization data you no longer want to keep.
6. **Destroy host secrets and environment files (cryptographic erasure):**
   - Shred and remove the master key-encryption key (`/etc/meshstead/keys/kek` or `$MESHSTEAD_KEY_DIR/kek`) along with `deploy/.env` and `deploy/.env.bak-*`:
     ```bash
     sudo shred -u /etc/meshstead/keys/kek 2>/dev/null || sudo rm -f /etc/meshstead/keys/kek
     shred -u deploy/.env deploy/.env.bak-* 2>/dev/null || rm -f deploy/.env deploy/.env.bak-*
     ```
   - Once `/etc/meshstead/keys/kek` and the Data Protection key ring are destroyed, any `SecretBlob` or provider-key ciphertext in forgotten backups cannot be decrypted.

---

## MicroVM Sandbox Security Notes

- `sandbox` runs as an unprivileged UID/GID (`10002` by default) with `cap_drop: [ALL]`, `no-new-privileges:true`, `read_only: true`, and `init: false` (PID 1 is `Meshstead.Sandbox`, marked non-dumpable).
- `compose.microvm.yaml` adds `/dev/kvm`, `group_add` for `MESHSTEAD_KVM_GID`, memory/CPU caps (`memswap_limit == mem_limit`), and binds `$MESHSTEAD_SANDBOX_DIR/vm/shared` read-only over `/run/meshstead-egress/vm/shared`.
- Workspaces have no network interface; outbound traffic passes over a per-workspace Unix socket through the core egress listener (`core:8091`) and 3-tier allow-list / Git Smart-HTTP credential broker.
- If a microVM guest agent is quarantined, `Admin -> Sandbox` identifies the workspace; inspect `docker compose --project-directory deploy logs sandbox` and clear `$MESHSTEAD_SANDBOX_DIR/vm/k/<folder>/host/compromised` as the sandbox UID to allow a fresh VM boot while preserving `/workspace`.

---

## Observability & Single-Instance Notes

- Set `OTEL_EXPORTER_OTLP_ENDPOINT` (gRPC `:4317` or HTTP `:4318`) to export Wolverine, Marten, and ASP.NET Core spans/metrics without message content, prompts, tool arguments, or secrets.
- Meshstead runs in single-instance `DurabilityMode.Solo`; multi-node scaling would require an external broker and SignalR backplane.
- See [docs/deployment.md](deployment.md) for the production deployment and rollback routine.

## PostgreSQL Storage Monitoring & Autovacuum Tuning

Open **Admin -> Infrastructure -> Sandbox** (backed by `GET /api/admin/storage`) to inspect total database size, measured user-table size, table count, live and dead row estimates, and `last_autovacuum` timestamps for the largest tables.

PostgreSQL's default autovacuum settings are fine for small homelab installs. On busy teams where dead tuples build up or table sizes grow faster than row counts, set `search_path` to your Meshstead schema (`meshstead` by default, matching `Meshstead:Database:Schema`) and apply tighter per-table autovacuum thresholds to churn-heavy Wolverine and Marten tables:

```sql
SET search_path TO meshstead;

-- High-churn Wolverine envelope queues (delete-heavy): vacuum and analyze early.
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

-- Frequently updated/pruned Marten documents.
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

-- High-volume telemetry, step records, and event stream tables.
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

Check `pg_stat_user_tables` (or refresh **Database storage** in Admin) after a few days of traffic. If a table still shows high `n_dead_tup` with old `last_autovacuum`, lower `autovacuum_vacuum_scale_factor` further or raise `autovacuum_vacuum_cost_limit` on the instance.

---

## Event Stream Growth & Stream Partitioning Notes

Meshstead keeps each chat's event stream short through two built-in mechanisms:

- **Linked continuation threads (`POST /api/threads/{threadId}/continue`):** Users can roll a long non-main thread into a fresh linked stream from the thread menu (or from the in-conversation suggestion banner that appears once a thread has been compacted twice or more). The new stream starts at version 1 with an audience-scoped `ThreadContinuedFrom` handoff summary projected into `ThreadSummaryRecord` at `UpToVersion = 0`, so every new message stays visible while the prior context leads the first prompt.
- **Deletion tombstoning (`TombstoneStream`):** Deleting a thread invokes `ThreadEraser`, which runs Marten's `TombstoneStream(threadId)` alongside single-statement deletes for projected documents so deleted chat streams and their events are physically removed from `mt_events` and `mt_streams`.

**Why neither `UseArchivedStreamPartitioning` nor `CompactStreamAsync<ConversationThread>` is enabled today:**

- **`UseArchivedStreamPartitioning` is intentionally not enabled:** Marten's active/archived PostgreSQL `LIST` partitioning only benefits workloads that archive streams via `ArchiveStream`. Meshstead currently has zero `ArchiveStream` callers and physically removes deleted threads with `TombstoneStream`, so enabling partitioning today would add table-rewrite migration downtime risk for zero benefit. `UseArchivedStreamPartitioning` (together with `EnableStrictStreamIdentityEnforcement`) should only be added if stream archival is introduced later.
- **`CompactStreamAsync<ConversationThread>` is intentionally not enabled:** Marten's stream compaction replaces raw stream events with a single aggregate snapshot. In Meshstead, a thread stream feeds multiple independent projections (`ConversationThread`, `MessageRecordProjection`, `TurnRecordProjection`, `TurnStepRecordProjection`, `ProviderCallRecordProjection`, and `ThreadSummaryRecordProjection`). Compacting the stream to `ConversationThread` alone would discard the underlying events needed by those sibling projections and prevent projection rebuilds and usage/message auditing. Linked continuation threads keep active streams bounded without breaking multi-projection replay.
