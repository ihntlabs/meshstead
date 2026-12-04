# Meshstead

Formerly Porchlight.

Meshstead is an open-source, self-hosted, multi-user platform for AI agents in .NET. People authenticate with real accounts (passkeys or passwords), conversations live in private or shared rooms with enforced audience visibility, and agents work in isolated workspaces with checkpoints, background memory learning, skills, scheduled jobs, MCP integrations, and Web Push / Telegram delivery.

---

## 60-Second Quickstart (Docker Compose)

Runs out of the box on **Linux, Windows/WSL2, macOS (Apple Silicon & Intel), ARM64, and non-KVM VPSes** with zero `.env` files, zero `sudo` setup, and isolated in-sandbox container workspaces (`Sandbox__Backend=container`):

```bash
git clone https://github.com/jeffcj/meshstead.git && cd meshstead
docker compose -f deploy/compose.quickstart.yaml up -d
```

Or build the images locally from source:

```bash
docker compose -f deploy/compose.quickstart.yaml up -d --build
```

Check health and grab your one-time setup link:

```bash
curl -s http://localhost:8080/health   # -> ok
docker compose -f deploy/compose.quickstart.yaml logs core | grep "set up Meshstead"
```

Open the printed `http://localhost:8080/setup#token=...` link in your browser, create your organization and admin account (passkey or password), add an LLM provider in **Admin → Providers**, and start chatting.

### What quickstart configures automatically

- **`Meshstead:Quickstart=true`:** `Meshstead:PublicUrl` defaults to `http://localhost:8080` (and live workspace previews auto-enable on `http://*.preview.localhost:8080`). Explicit `Meshstead:PublicUrl` values still enforce HTTPS for non-localhost hosts.
- **Persistent 256-bit secrets key:** When no external key mount (`/run/meshstead-keys`) or `Meshstead:Secrets:KeyDir` is configured, core generates and persists a `0400` 32-byte key under `/data/secrets/kek` inside the `core-data` Docker volume.
- **Named Docker volumes:** `core-data`, `pg-data` (`pgvector/pgvector:pg17`), and `sandbox-data` persist data cleanly without host-path permissions setup.

> [!NOTE]
> `deploy/compose.quickstart.yaml` uses default internal tokens on Docker's `internal: true` networks for local/personal evaluation. For internet-facing or multi-tenant deployments, use the hardened setup below.

---

## Hardened & KVM MicroVM Deployment

For production servers with automatic Caddy HTTPS (`deploy/compose.https.yaml`), external host key custody (`deploy/keys.sh`), daily off-box backups (`deploy/backup.sh`), and optional per-workspace Cloud Hypervisor KVM microVMs (`deploy/compose.microvm.yaml`):

```bash
sudo deploy/setup.sh --domain meshstead.example.org
cd deploy && docker compose up -d
```

See [docs/hardened-deployment.md](docs/hardened-deployment.md) for the full operator guide and [docs/deployment.md](docs/deployment.md) for the deploy/rollback routine.

---

## Architecture & Key Features

- **Identity & Scope Wall:** Multi-user orgs, private and shared rooms, per-person `ApprovalAuthority`, and scoped memory / `session_search` / credentials.
- **Execution Isolation Wall (`ISandboxRunner`):** Two-tier sandbox behind `Meshstead.Sandbox`:
  - **Container** *(default everywhere)*: isolated workspace directories inside `sandbox` with checkpoints and loopback web preview.
  - **MicroVM** *(Linux KVM)*: per-workspace Cloud Hypervisor VM with dedicated kernel and nested container support.
- **Credential Custody Wall:** Platform keys, Git Smart-HTTP tokens, and user secrets stay in `core` and are never exposed into shared workspaces.
- **Durable Turns:** Event-sourced Marten storage + Wolverine durable queues, provider fallback chains, Web Push PWA, Telegram adapter, and Streamable HTTP / stdio MCP servers.

---

## Build and Test

Requirements: .NET SDK 10.0.300+, Node 24 with `pnpm`, and Docker or Podman (for Testcontainers) or `MESHSTEAD_TEST_PG`.

```bash
dotnet build Meshstead.slnx
dotnet test --project tests/Meshstead.Core.Tests
dotnet test --project tests/Meshstead.Sandbox.Tests
dotnet test --project tests/Meshstead.Web.Tests
```

Web frontend (`web/`):

```bash
pnpm -C web install
pnpm -C web dev        # Vite on :5173 (proxies /api and /hubs to :5000)
pnpm -C web typecheck
pnpm -C web test
pnpm -C web build      # emits to src/Meshstead.Web/wwwroot
```

See [docs/testing.md](docs/testing.md) for specification conventions and [docs/roadmap.md](docs/roadmap.md) for active priorities.

---

## License

Meshstead is licensed under the GNU Affero General Public License v3.0 only (`AGPL-3.0-only`); see [LICENSE](LICENSE).
