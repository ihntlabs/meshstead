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
- **Knowledge, Memory & Extensibility:** Knowledge base with hybrid full-text + semantic search, `agentskills.io` skill packs, background `MemoryLearner` + People Cards, pluggable external memory (`Hindsight` / MCP external memory providers), MCP servers (Streamable HTTP & persistent `stdio` + registry catalog), Home Assistant, and an encrypted Vault.
- **Models, Voice & APIs:** Anthropic (with 4-breakpoint prompt caching), OpenAI / ChatGPT account sign-in, OpenRouter, Google Gemini, DeepSeek, Groq, Mistral, xAI, local models (Ollama, LM Studio), provider fallback chains, Voice TTS/STT (`/v1/audio/*` + channel voice notes), and an OpenAI-compatible `/v1/*` API with personal API keys.

---

## Planned / Up Next

### Wave 1 — Trust, Safety & Active Bug Sweep *(In Progress)*

- **Deactivation Enforcement:** Block deactivated members across external channels (Telegram, Discord, Slack), notification delivery, scheduled/arrival jobs, unused channel link codes, and active SignalR sessions.
- **Strict Personal API Key Scoping:** Restrict `chat`-only keys strictly to `/v1/*` (`Policies.ApiChat`), and `admin`-scoped keys to `/v1/*` + `[Authorize(Policy = Policies.Admin)]`.
- **Daily Reliability Fixes:** Fix streaming scroll-snap in chat (`Conversation.vue`), per-thread persistent composer drafts with failed-send text/attachment preservation, Board card 15s poll edit-wipe fix, Jobs arrival-trigger wire hydration (`JobArrivalView`), Google Calendar attendee invites (`sendUpdates=all`), and alert-dialog confirmations on unconfirmed destructive actions (Boards, Knowledge, Channels, Providers, API keys, Standing approvals).

### Wave 2 — Table-Stakes Daily Usability & Account Recovery

- **Complete Sign-in & Passkey Lifecycle:** List, enroll, rename, and revoke multiple passkeys while signed in; remove password; active sessions & sign out elsewhere; CLI `recovery-invite` break-glass; OIDC error UI redirect + SSO-only switch.
- **Optional System / Transactional Email *(opt-in, zero-config off by default; cleanly separate from user `MailCalendar`)*:** Optional `Person.Email`, one-click email invites, self-service password/passkey recovery, security alerts, admin operational alerts, and optional offline email digest.
- **Everyday Chat & Search:** User-facing message/thread search (exposing `MartenConversationReader.SearchAsync`), extending `QuickJumpDialog.vue` (`Cmd/Ctrl+K`) to search threads and navigate to Work boards, `"Load older messages"` pagination past 100, Copy message / Copy code block, Retry failed turn, recent-activity room/thread sorting, full chat transcripts & user attachments in ZIP export, orphaned draft attachment sweeper (recurring Wolverine job reaping unclaimed `MessageId == null` draft uploads older than 24h), manual Light/Dark theme override (in addition to following system `prefers-color-scheme`), and offline PWA shell / Web Share Target.
- **Day-0 Admin Onboarding:** Post-setup welcome checklist, LLM provider Test connection, automatic browser timezone capture at setup/registration, Org Settings (rename org), and starter Household/Generalist soul template.

### Wave 3 — Complete Built-In Power Features & Cost Governance

- **Shared Lists, Jobs & OAuth Mail/Git:** Shared Lists UI (human view/check-off over existing `SharedList`), full Jobs UI (create/edit cron jobs, inspect prompt, run history & link to last output), and per-person OAuth connect flows for Google Mail/Calendar & GitHub (plus read-only/draft-only mail modes, email body displayed on approval cards, and JMAP/CalDAV iTIP attendee invites).
- **Memory, Knowledge & Skills Polish:** Surface People Cards in UI, learned-memory export toggle, Skill create form + version diff viewer, Knowledge chunk/embedding-status viewer & URL clipper.
- **Channel Media, Touch Boards, Storage & Cost Governance:** Channel media (inbound photos/PDFs, outbound agent images/files on Telegram/Discord/Slack), optional S3-compatible `IArtifactFileStore` (MinIO, Cloudflare R2, Backblaze B2, Garage, AWS S3 — opt-in via config, keeping local `/data/artifacts` as the zero-config default and server-proxied authorized reads), touch-friendly Boards drag/reorder + human assignee/comment notifications, and Admin Cost Governance (dollar cost estimates, per-user attribution, spend caps/alerts, Audit log UI).

### Wave 4 — Enterprise Scale & Ecosystem Expansion

- **Microsoft Teams Channel Adapter:** Native Teams integration with per-channel tool scoping.
- **Enterprise & SaaS Integrations:** MCP OAuth 2.1 and per-person SaaS connections (Notion, Linear, Atlassian, Figma).
- **Pluggable Remote Sandbox Backends:** Support for remote cloud sandboxes (Daytona, Modal, E2B) for Kubernetes and non-KVM cloud deployments.
- **Multi-Node Scaling:** External message broker and SignalR backplane support beyond single-instance `DurabilityMode.Solo` (paired with Wave 3's optional S3-compatible artifact storage).
