# Hardened Production Deployment

For personal or trusted-LAN use, start with the single-command [Quickstart](/guide/quickstart) (`deploy/compose.quickstart.yaml`). If you want HTTPS on phones and LAN devices without a public domain, see [Homelab & Tailscale HTTPS](/deploy/homelab-https).

This guide covers internet-facing and multi-user deployments using `deploy/compose.yaml`, `deploy/setup.sh`, external host key custody (`deploy/keys.sh`), automatic Caddy HTTPS (`deploy/compose.https.yaml`), and optional Cloud Hypervisor KVM microVMs (`deploy/compose.microvm.yaml`).

## Requirements

A Linux `x86_64` host with:

- **Docker Engine** with Compose v2 (`docker compose version`), or **rootful Podman** with `/var/run/docker.sock` linked (`podman-docker`) and `podman-restart.service` enabled.
- `git`, `openssl`, `setpriv` (`util-linux`), and `ss` (`iproute2`).
- **KVM (`/dev/kvm`)** owned by a non-root group (such as `kvm`) for per-workspace Cloud Hypervisor microVMs. Without `/dev/kvm`, `Sandbox__Backend=auto` falls back to in-sandbox container workspaces unless `compose.microvm.yaml` is explicitly required.
- **HTTPS** for any non-localhost address (required by WebAuthn/passkeys).

## Install with `deploy/setup.sh`

```bash
git clone https://github.com/ihntlabs/meshstead.git && cd meshstead
sudo deploy/setup.sh --domain meshstead.example.org
cd deploy && docker compose up -d
```

Common flags:

- `--url https://<address>`: explicit public URL (`Meshstead__PublicUrl`). Only `http://localhost` may use plain HTTP.
- `--domain <name>`: enables `compose.https.yaml` with Caddy on ports 80/443 and sets `Meshstead__Proxy__KnownProxies__0` to Caddy's fixed IP (`172.30.80.2`).
- `--preview-domain <name>`: dedicated single-host domain for live workspace previews through Caddy (`Caddyfile.preview`, requires `--domain`).
- `--engine docker|podman`: choose container engine explicitly.
- `--from <folder>`: supply `cloud-hypervisor` and `vmlinux` from a local directory (`deploy/vm/fetch.sh`).
- `--no-build`: generate `.env`, keys, and directories without building images.

First-run verification:

```bash
curl -s http://localhost:8780/health   # -> ok
docker compose --project-directory deploy logs core | grep "set up Meshstead"
```

Re-print an unconsumed setup link:

```bash
docker compose --project-directory deploy exec core dotnet Meshstead.Web.dll setup-link
```

::: warning Always load `deploy/.env`
Run Compose from `deploy/` or pass `--project-directory deploy` so `deploy/.env` and its `COMPOSE_FILE` list (`compose.yaml`, `compose.microvm.yaml`, `compose.https.yaml`) are loaded. Passing `-f deploy/compose.yaml` directly ignores `COMPOSE_FILE`.
:::

## Strict mode & external reverse proxies

In hardened deployments, `Meshstead:PublicUrl` is required unless `Meshstead:Quickstart=true` or `Meshstead:Strict=false`. You can force strict startup validation explicitly with:

```bash
Meshstead__Strict=true
```

When running behind Traefik, nginx, or an external Caddy instance:

1. Run `sudo deploy/setup.sh --url https://<your-host>`.
2. Forward traffic to port `8780`.
3. Set `Meshstead__Proxy__KnownProxies__0` in `deploy/.env` to your proxy's source IP so `X-Forwarded-*` headers and per-IP password rate limits work accurately (`deploy/traefik-meshstead.yml` provides a sample route).

## External secrets key custody (`deploy/keys.sh`)

User connection tokens and Vault secrets are envelope-encrypted: each secret has its own data key wrapped by a 256-bit key-encryption key (`kek`).

In `deploy/compose.yaml`, host directory `/etc/meshstead/keys` is mounted read-only at `/run/meshstead-keys`, **outside** `/data` and backups:

```bash
sudo deploy/keys.sh init      # generates /etc/meshstead/keys/kek (0400, uid 1654) and prints recovery key once
docker compose --project-directory deploy restart core
```

Store the printed 14-group recovery key in a password manager, never alongside backups. On a new host:

```bash
sudo deploy/keys.sh restore   # reads recovery key from stdin; --replace keeps old kek as kek.replaced
```

`core` refuses keys that are missing, not 32 bytes, readable by group/other, or located inside `/data`.

## Egress floor (`MESHSTEAD_HOST_ADDRESSES`)

`web_fetch` and the workspace egress gate always block loopback, link-local, and cloud metadata ranges. `Meshstead__Egress__FloorFromInterfaces=true` adds the container's own bridge subnets, and `MESHSTEAD_HOST_ADDRESSES` (populated by `setup.sh` from `hostname -I`) blocks the host's own IPv4/IPv6 addresses.

## MicroVM sandbox security notes

- `sandbox` runs as an unprivileged UID/GID (`10002` by default) with `cap_drop: [ALL]`, `no-new-privileges:true`, `read_only: true`, and `init: false` (PID 1 is `Meshstead.Sandbox`, marked non-dumpable).
- `compose.microvm.yaml` adds `/dev/kvm`, `group_add` for `MESHSTEAD_KVM_GID`, `memswap_limit == mem_limit`, and binds `$MESHSTEAD_SANDBOX_DIR/vm/shared` read-only over `/run/meshstead-egress/vm/shared`.
- Guest VMs have no network interface; outbound traffic passes over a per-workspace Unix socket through `core:8091`.
- If a guest agent is quarantined, inspect **Admin → Infrastructure & Safety** and `sandbox` logs, then clear `$MESHSTEAD_SANDBOX_DIR/vm/k/<folder>/host/compromised` as the sandbox UID to boot a fresh VM while preserving `/workspace`.

## Observability & scaling notes

- Set `OTEL_EXPORTER_OTLP_ENDPOINT` (gRPC `:4317` or HTTP `:4318`) to export Wolverine, Marten, and ASP.NET Core spans/metrics without prompts, message content, tool arguments, or secrets.
- Meshstead currently runs in single-instance `DurabilityMode.Solo`; optional S3-compatible artifact storage is available via `IArtifactFileStore`.

Continue to [Operations, Backups & Rollback](/deploy/operations) for day-2 procedures.
