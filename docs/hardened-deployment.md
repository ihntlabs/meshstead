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

Back up the database, Data Protection key ring (`/data/keys`), and shared artifacts (`/data/artifacts`) before upgrading:

```bash
./deploy/backup.sh
git pull
sudo deploy/setup.sh
docker compose --project-directory deploy up -d
```

`deploy/backup.sh` creates `meshstead-<date>.dump`, `meshstead-keys-<date>.tar.gz`, and `meshstead-artifacts-<date>.tar.gz` (retained for `MESHSTEAD_BACKUP_DAYS`, default 14; optional off-box rsync via `MESHSTEAD_BACKUP_OFFBOX`). It intentionally never includes `/etc/meshstead/keys/kek`.

To restore while `core` is stopped:

```bash
cd deploy
docker compose stop core
sudo ./keys.sh restore
docker compose exec -T postgres sh -c 'pg_restore -U "$POSTGRES_USER" -d "$POSTGRES_DB" --clean' < ../backups/meshstead-<date>.dump
docker compose run --rm --no-deps -T --entrypoint tar core -C /data -xzf - < ../backups/meshstead-keys-<date>.tar.gz
docker compose run --rm --no-deps -T --entrypoint tar core -C /data -xzf - < ../backups/meshstead-artifacts-<date>.tar.gz
docker compose start core
```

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
