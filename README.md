# Meshstead

Meshstead is an open-source, self-hosted home for AI agents built for households, families, and small teams. Everyone gets their own account, private 1-on-1 chats, and shared rooms with real privacy boundaries — while agents work in isolated workspaces and reach you across the web app, Telegram, Discord, and Slack.

---

## What you can do with it

- **Real multi-user spaces:** Individual accounts with passkeys, passwords, or OIDC/SSO, private agent DMs alongside shared family or team rooms, and strict boundaries so one person's private chats, memories, and credentials never leak into someone else's room.
- **Chat where you already are:** Installable web app / PWA with Web Push notifications, plus native **Telegram**, **Discord**, and **Slack** bots (including optional per-agent bots, slash commands, approval buttons, voice notes, and active-channel routing so chatting in a channel doesn't double-buzz your phone).
- **Isolated workspaces & built-in browser:** Agents write code, run commands, and serve live web previews inside sandboxed workspaces (Cloud Hypervisor KVM microVMs on Linux servers, or container workspaces everywhere else) with automatic per-turn checkpoints. A built-in headless browser lets agents interact with live web pages and stream their screen right into chat when you want to watch or step in.
- **Multi-agent teams & Kanban boards:** Run multiple agents with different roles and models, let them delegate focused work to subagents, or track bigger tasks on Kanban boards where a coordinator triages cards and dispatches builder and reviewer agents.
- **Knowledge, memory, skills & automation:** Agents index knowledge collections (hybrid full-text + semantic search), remember facts and people context in the background (with optional Hindsight/Honcho external memory), import/export `agentskills.io` skill packs, follow workspace instructions (`AGENTS.md` / `CLAUDE.md`), search past sessions, and run scheduled or event-triggered jobs.
- **Connected to your tools & home:** Built-in **Mail & Calendar** (JMAP, IMAP, CalDAV, Google), **Home Assistant**, **MCP servers** (HTTP and persistent `stdio`), and an encrypted **Vault** for secrets and personal credentials with human-in-the-loop approval cards for sensitive actions.
- **Bring your own models, voice & APIs:** Works with Anthropic, OpenAI, OpenRouter, Google Gemini, DeepSeek, Groq, Mistral, xAI, local models (Ollama, LM Studio), ChatGPT account sign-in, or any OpenAI-compatible endpoint with automatic fallback chains — plus Voice TTS/STT and an OpenAI-compatible `/v1/*` API with personal API keys.

---

## Quickstart

Runs out of the box on **Linux, Windows (WSL2), macOS (Apple Silicon & Intel), ARM64, and non-KVM VPSes** with no `.env` file or host setup:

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

Open the printed `http://localhost:8080/setup#token=...` link in your browser, create your organization and admin account, add a model provider under **Agents, Models & Usage → Model keys**, and start chatting.

> [!NOTE]
> The quickstart stack uses container workspaces and local defaults intended for personal or trusted-LAN use. For internet-facing servers, see [Production Deployment](#production-deployment) below.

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
