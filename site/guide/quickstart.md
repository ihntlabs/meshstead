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
| Secrets key (KEK) | Auto-generated `0400` 32-byte key at `/data/secrets/kek` inside `core-data` |
| Docker volumes | `core-data`, `pg-data`, `sandbox-data` |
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

## Next steps

- Learn how [Spaces & Privacy](/guide/spaces-and-privacy) isolate private chats from shared rooms.
- Set up [Homelab & Tailscale HTTPS](/deploy/homelab-https) when accessing Meshstead from phones or other LAN devices.
- Configure [Models & Local-First Routing](/guide/models-and-routing).
- Pair your laptop with [meshstead-node](/guide/meshstead-node) for isolated `--clone` Git work.
- Connect [Telegram, Discord, Slack](/guide/channels) or custom [`bridge-v1` bridges](/guide/channel-bridges).
