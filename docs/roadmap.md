# Meshstead Roadmap

## Product Vision & Principles

Meshstead is an open-source, self-hosted, multi-user AI agent platform built with **.NET 10 (Wolverine + Marten on PostgreSQL/`pgvector`)** and **Vue 3.5 + Vite 8**.

- **Zero-config quickstart:** Single-command `docker compose -f deploy/compose.quickstart.yaml up -d` works out of the box on Linux, macOS (Apple Silicon & Intel), Windows (WSL2), ARM64, and non-KVM VPSes.
- **Scale up to hardened isolation:** On Linux `x86_64` servers with `/dev/kvm`, `deploy/setup.sh` enables per-workspace Cloud Hypervisor microVMs, automatic Caddy HTTPS, and external secrets key custody.

### Three Structural Security Walls

1. **Identity & Scope Wall (`core`):** Per-person authentication (WebAuthn passkeys, passwords, OIDC/SSO), org/role membership, and strict audience scoping across rooms, memories, scheduled jobs, and `session_search` alongside per-person `ApprovalAuthority`.
2. **Execution Isolation Wall (`Meshstead.Sandbox`):** Agent commands never run on the host OS or inside `core`, and never touch Postgres, LLM API keys, or `core` internal state.
   - **MicroVM tier** *(default on Linux `x86_64` with `/dev/kvm`)*: Cloud Hypervisor per-workspace kernel isolation.
   - **Container tier** *(default in quickstart and automatic fallback without KVM)*: isolated per-workspace directories inside the unprivileged `sandbox` container.
3. **Credential Custody Wall (`core`):** Provider keys, sealed secrets, Git Smart-HTTP/SSH tokens, and Vault credentials stay in `core` and are never exposed into shared workspaces.

---

## Shipped Today

- **Multi-user Auth & Spaces:** Passkeys/WebAuthn, passwords with rate limiting, OIDC/SSO (Entra ID, Okta, Google, Authentik/Pocket ID), private 1-on-1 chats, shared rooms, and strict privacy boundaries.
- **Messaging Channels:** Installable Web PWA with Web Push notifications, plus native **Telegram**, **Discord**, and **Slack** adapters (including per-agent bots, slash commands, approval cards, and active-channel routing).
- **Isolated Workspaces & Built-in Browser:** Container and KVM MicroVM sandbox runners, automatic per-turn checkpoints with undo/redo, live isolated-origin workspace previews, persistent background `process` execution, `edit_file` / `search_files`, built-in Playwright Chromium browser with live screen streaming, Git Smart-HTTP/SSH credential brokers, and SSRF egress controls.
- **Multi-Agent Orchestration & Automation:** Subagent delegation (`delegate_task`), Kanban work boards with `CardWorkflowSaga` dispatchers, scheduled & event-triggered jobs, and standards-first **Mail & Calendar** (JMAP, IMAP, CalDAV, Google).
- **Knowledge, Memory & Extensibility:** Knowledge base with hybrid full-text + semantic search, `agentskills.io` skill packs, background `MemoryLearner` + People Cards, pluggable external memory (`Hindsight` / `Honcho`), MCP servers (Streamable HTTP & persistent `stdio` + registry catalog), Home Assistant, and an encrypted Vault.
- **Models, Voice & APIs:** Anthropic (with 4-breakpoint prompt caching), OpenAI / ChatGPT account sign-in, OpenRouter, Google Gemini, DeepSeek, Groq, Mistral, xAI, local models (Ollama, LM Studio), provider fallback chains, Voice TTS/STT (`/v1/audio/*` + channel voice notes), and an OpenAI-compatible `/v1/*` API with personal API keys.

---

## Planned / Up Next

- **Microsoft Teams Channel Adapter:** Native Teams integration with per-channel tool scoping.
- **Enterprise & SaaS Integrations:** MCP OAuth 2.1 and per-person SaaS connections (Notion, Linear, Atlassian, Figma).
- **Pluggable Remote Sandbox Backends:** Support for remote cloud sandboxes (Daytona, Modal, E2B) for Kubernetes and non-KVM cloud deployments.
- **Multi-Node Scaling:** External message broker and SignalR backplane support beyond single-instance `DurabilityMode.Solo`.
