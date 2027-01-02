# Meshstead

**An open-source, self-hosted home for AI agents.** Built for households, families, and small teams: everyone gets their own account, private 1-on-1 chats, and shared rooms with real privacy boundaries — while agents work in isolated workspaces and reach you across the web app, Telegram, Discord, Slack, and custom `bridge-v1` bridges.

![Meshstead chat with live workspace preview](docs/screenshots/hero-chat-preview-garden-light.png)

---

## Quickstart (60 Seconds, Zero Config)

Runs out of the box on **Linux, Windows (WSL2), macOS (Apple Silicon & Intel), ARM64, and non-KVM VPSes** with no `.env` file or host setup:

```bash
git clone https://github.com/ihntlabs/meshstead.git && cd meshstead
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

Open the printed `http://localhost:8080/setup#token=...` link in your browser, create your organization and admin account, pick a local (Ollama / LM Studio) or cloud model in Quick Start (or later under **Admin → Agents & Models**), and start chatting.

Back up your quickstart stack at any time with `./deploy/backup.sh --quickstart` (writes database, keys and secrets, files and app databases, and workspace archives to `backups/`).
See [docs/hardened-deployment.md](docs/hardened-deployment.md#quickstart-backups--restore) for scheduled runs, off-box copies, and non-destructive restore commands.

> [!NOTE]
> The quickstart stack uses container workspaces and local defaults intended for personal or trusted-LAN use. For internet-facing servers, see [Production Deployment](#production-deployment).

---

## Three Structural Security Walls

| Wall | Enforced In | What It Guarantees |
| --- | --- | --- |
| **1. Identity & Scope** | `core` | Per-person passkeys/passwords/OIDC, private 1-on-1 rooms vs. shared rooms, scoped memory & `session_search`, and per-person `ApprovalAuthority`. |
| **2. Execution Isolation** | `sandbox` & `meshstead-node` | Cloud Hypervisor KVM microVMs (Linux `x86_64`) give each workspace its own kernel; the quickstart container tier isolates commands from the host and `core` inside a shared unprivileged sandbox container (for personal or trusted-LAN use); `meshstead-node run --clone` isolates local Git clones. |
| **3. Credential Custody** | `core` | LLM keys, sealed Vault secrets (`meshstead_sec_*` placeholders), Git Smart-HTTP/SSH credentials, and lazy-refreshing OAuth tokens never enter workspaces. |

---

## What You Can Do With It

- **Real multi-user spaces:** Private 1-on-1 chats alongside shared family/team rooms, with strict boundaries so private memories, chats, and credentials never leak across users.
- **Chat where you already are:** Installable Web PWA with Web Push notifications, native **Telegram**, **Discord**, and **Slack** bots, plus out-of-process **`bridge-v1`** bridges for **Matrix**, **Signal**, **WhatsApp**, **Microsoft Teams**, and custom HTTP endpoints ([protocol guide](docs/channel-bridge-protocol.md)).
- **Isolated workspaces & live previews:** KVM microVMs, container sandboxes, `meshstead-node --clone` / worktree local workspaces, SSH remote targets, automatic checkpoints, and a built-in Playwright Chromium browser + live `WorkspacePreviewPanel`.
- **Multi-agent teams & Kanban boards:** Coordinator and specialist agents, subagent delegation with per-call `model_tier`, `ask_advisor` verification, and Kanban boards dispatched via Wolverine sagas.
- **Lean harness & local-first model routing:** Slim prompt & deferred `tool_search`, local-first Ollama/LM Studio escalation on verification failures, optional System-One classifier triage (Gemini Decisions / Jev), and live `ui-card` + SEP-1865 `mcp-app` widgets.
- **Knowledge, memory, skills & tools:** Hybrid full-text + `pgvector` knowledge collections, background `MemoryLearner`, `agentskills.io` packs, Mail & Calendar (JMAP/IMAP/CalDAV/Google), Home Assistant, MCP servers, and an encrypted Vault.

---

## Screenshots

| Local Git Clone (`--clone`) | Kanban Agent Boards |
| :---: | :---: |
| ![Local Git Clone workspace switcher](docs/screenshots/workspace-switcher-clone-garden-light.png) | ![Kanban boards and agents](docs/screenshots/boards-agents-dusk-dark.png) |
| **Channel Bridges (`bridge-v1`)** | **Mobile Chat & Approvals** |
| ![Admin integrations and channel bridges](docs/screenshots/admin-integrations-bridges-garden-dark.png) | ![Mobile chat and approval card](docs/screenshots/mobile-chat-approval-garden-dark.png) |

---

## Production Deployment

For internet-facing deployments with automatic Caddy HTTPS, external host key custody, automated backups, and optional KVM microVM isolation:

```bash
sudo deploy/setup.sh --domain meshstead.example.org
cd deploy && docker compose up -d
```

See [docs/hardened-deployment.md](docs/hardened-deployment.md) for the full operator guide and [docs/deployment.md](docs/deployment.md) for the deploy and rollback routine.

---

## Documentation

- [Architecture & Quickstart Internals](docs/architecture.md)
- [Channel Bridge Protocol (`bridge-v1`)](docs/channel-bridge-protocol.md)
- [Hardened Deployment Guide](docs/hardened-deployment.md)
- [Deploy & Rollback Routine](docs/deployment.md)
- [Roadmap](docs/roadmap.md)
- [Testing Conventions](docs/testing.md)

---

## Development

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

---

## License

Meshstead is licensed under the GNU Affero General Public License v3.0 only (`AGPL-3.0-only`); see [LICENSE](LICENSE).
