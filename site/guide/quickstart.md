# Quickstart

Run Meshstead locally with Docker Compose. No `.env` file or host configuration is required.

## 1. Clone and start

<QuickstartCopyBar />

Clone the repository and start the Compose stack:

```bash
git clone https://github.com/ihntlabs/meshstead.git && cd meshstead
docker compose -f deploy/compose.quickstart.yaml up -d
```

To build images locally from source instead of pulling prebuilt images from GHCR:

```bash
docker compose -f deploy/compose.quickstart.yaml up -d --build
```

## 2. Check health and grab your setup link

Wait a few seconds for PostgreSQL (`pgvector`) and `core` to initialize, then verify `/health` and print the one-time setup link:

```bash
curl -s http://localhost:8080/health   # -> ok
docker compose -f deploy/compose.quickstart.yaml logs core | grep "set up Meshstead"
```

Open the printed `http://localhost:8080/setup#token=...` URL in your browser.

::: tip If the setup link scrolled out of view
You can re-print an unconsumed setup link at any time:

```bash
docker compose -f deploy/compose.quickstart.yaml exec core dotnet Meshstead.Web.dll setup-link
```
:::

## 3. Finish Day-0 Quick Start

Inside the setup flow:

1. Name your organization and create your admin account (WebAuthn passkey or password).
2. In **Quick Start**, let Meshstead detect a local **Ollama** or **LM Studio** server, or paste a cloud provider API key (Anthropic, OpenAI, Google Gemini, OpenRouter, and others).
3. Start chatting in your private 1-on-1 room, or invite household/team members from **Admin → Members & Rooms**.

## What `compose.quickstart.yaml` sets up automatically

| Setting / Resource | Quickstart Default |
| --- | --- |
| Public URL | `http://localhost:8080` (`Meshstead:Quickstart=true`) |
| Live workspace previews | `http://*.preview.localhost:8080` |
| Sandbox backend | `container` (unprivileged `sandbox` container with `cap_drop: [ALL]`) |
| Secrets key | Auto-generated `0400` 32-byte key at `/data/secrets/kek` inside `core-data` |
| Docker volumes | `core-data`, `pg-data`, `sandbox-data`, `quickstart-secrets` |
| Internal networks | `db` and `sandbox` (`internal: true`) |

::: warning Local & trusted-LAN scope
The quickstart stack uses container workspaces and default internal tokens meant for personal or trusted-LAN use. For internet-facing or multi-tenant deployments with Caddy HTTPS, external host key custody (`/etc/meshstead/keys/kek`), and optional Cloud Hypervisor KVM microVMs, follow the [Hardened Production Deployment](/deploy/hardened) guide.
:::

## Optional overrides

All ports and image tags in `deploy/compose.quickstart.yaml` have safe defaults and can be overridden in your shell:

```bash
MESHSTEAD_PORT=8088 docker compose -f deploy/compose.quickstart.yaml up -d
```

- `MESHSTEAD_PORT`: host port mapped to `core:8080` (default `8080`). `Meshstead:PublicUrl` (`http://localhost:<port>`) and automatic `http://*.preview.localhost:<port>` follow this port automatically.
- `MESHSTEAD_PUBLIC_URL`: explicit public URL (non-localhost URLs still enforce `https://`).
- `MESHSTEAD_PREVIEW_URL`: custom preview origin when not using `*.preview.localhost`.
- `MESHSTEAD_SANDBOX_CONTAINER_CPUS` / `MESHSTEAD_SANDBOX_CONTAINER_MEMORY`: resource limits for the `sandbox` container (defaults `2` CPUs, `2g`).
- `MESHSTEAD_SANDBOX_MACHINE_MB`: per-workspace memory budget in MB (default `2048`).
- `MESHSTEAD_BACKUP_DAYS`: days that `deploy/backup.sh` keeps backup archives (default `14`).
- `MESHSTEAD_BACKUP_OFFBOX`: optional `rsync` destination passed to `deploy/backup.sh` for off-box archive copies.

## Backups and restore

Run `deploy/backup.sh` with `--quickstart` to back up your stack:

```bash
./deploy/backup.sh --quickstart
```

Bare `./deploy/backup.sh` also detects an initialized quickstart stack automatically when `deploy/.env` is absent. Archives are written to `backups/` with mode `0600` and retained for `MESHSTEAD_BACKUP_DAYS` days (default `14`):

- `meshstead-<date>.dump`: PostgreSQL database dump (accounts, chats, rooms, boards, knowledge index, and encrypted secret records).
- `meshstead-keys-<date>.tar.gz`: data protection key ring (`/data/keys`) and the quickstart secrets key (`/data/secrets`, when present). Without `/data/secrets`, saved connections and vault entries cannot be decrypted after a restore.
- `meshstead-artifacts-<date>.tar.gz`: uploaded chat files, saved tool outputs, published app bundles, uploaded app files, and per-app SQLite databases (`app-dbs`).
- `meshstead-workspaces-<date>.tar.gz`: persistent personal (`p-`), shared room (`r-`), and org MCP stdio (`m-`) workspaces. Ephemeral scratch runs (`s-`), transient top-level swap folders, runtime egress sockets, and undo checkpoints are excluded.

Disposable state is excluded on purpose: `/data/knowledge-git` re-clones on the next sync, `/data/setup-token` is only used on first run, and `quickstart-secrets` holds internal RPC tokens regenerated at startup.

### Consistent snapshots and nightly cron

Online backups take a consistent PostgreSQL snapshot, while live per-app SQLite databases (`app-dbs`) and active workspace files are copied on a best-effort basis. Before an upgrade or migration, stop `core` and `sandbox` (leaving `postgres` running) so those files are quiet on disk:

```bash
docker compose -f deploy/compose.quickstart.yaml stop core sandbox
./deploy/backup.sh --quickstart
docker compose -f deploy/compose.quickstart.yaml start core sandbox
```

For nightly cron runs, create `backups/` first so shell log redirection works on the first night:

```bash
mkdir -p /path/to/meshstead/backups
```

```text
15 3 * * *  /path/to/meshstead/deploy/backup.sh --quickstart >> /path/to/meshstead/backups/backup.log 2>&1
```

### Non-destructive restore

These commands work for both an in-place rollback and a fresh machine with empty volumes. Run them from the repository root with the same environment overrides (`COMPOSE_PROJECT_NAME`, `MESHSTEAD_DB`, `MESHSTEAD_DB_USER`, `POSTGRES_PASSWORD`, `MESHSTEAD_PORT`) you used to start the stack. Replace `docker compose` with `podman compose` if you run Podman without `docker`.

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

Each archive extracts into a staging directory on the target volume and checks for its expected root folder before moving the old directory aside and swapping the new one in. If an archive is corrupt or wrong, the command exits `1` and leaves live data intact. `pg_restore` uses `--single-transaction`, so a bad dump rolls back cleanly. Once extraction succeeds, post-backup `/data/setup-token`, `/data/knowledge-git`, and `/data/sandbox/workspaces/c` undo checkpoints are removed to match the restored database.

## Next steps

- Learn how [Spaces & Privacy](/guide/spaces-and-privacy) isolate private chats from shared rooms.
- Set up [Homelab & Tailscale HTTPS](/deploy/homelab-https) when accessing Meshstead from phones or other LAN devices.
- Configure [Models & Local-First Routing](/guide/models-and-routing).
- Pair your laptop with [meshstead-node](/guide/meshstead-node) for isolated `--clone` Git work.
- Connect [Telegram, Discord, Slack](/guide/channels) or custom [`bridge-v1` bridges](/guide/channel-bridges).
