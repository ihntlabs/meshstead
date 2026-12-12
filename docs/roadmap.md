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

- **Multi-user Auth & Spaces:** Passkeys/WebAuthn (list, enroll, rename, and revoke multiple passkeys while signed in; remove password; active sessions & sign out elsewhere; CLI `recovery-invite` break-glass), passwords with rate limiting, OIDC/SSO (Entra ID, Okta, Google, Authentik/Pocket ID, SSO-only mode, error banner redirect), private 1-on-1 chats, shared rooms, and strict privacy boundaries.
- **Everyday Chat, Search & Theme Polish:** Full-text message & thread search (`Cmd/Ctrl+K` quick jump + Work boards navigation), `"Load older messages"` pagination past 100, Copy message & Copy code block, Retry failed turn, recent-activity room/thread sorting, full chat transcripts & posted user attachments in ZIP export, hourly orphaned draft attachment sweeper, manual Light/Dark/System theme override, offline PWA shell, and Web Share Target (`/share`).
- **Trust, Safety & Daily Reliability:** Full deactivation enforcement across external channels, notifications, jobs, and active SignalR sessions; strict personal API key scoping (`/v1/*` + role checks); persistent per-thread composer drafts with failed-send restoration; streaming scroll-snap stability; Board card poll edit protection; Google Calendar attendee invites (`sendUpdates=all`); and alert-dialog confirmations on destructive actions.
- **Messaging Channels:** Installable Web PWA with Web Push notifications, plus native **Telegram**, **Discord**, and **Slack** adapters (including per-agent bots, slash commands, approval cards, and active-channel routing).
- **Isolated Workspaces & Built-in Browser:** Container and KVM MicroVM sandbox runners, automatic per-turn checkpoints with undo/redo, live isolated-origin workspace previews, persistent background `process` execution, `edit_file` / `search_files`, built-in Playwright Chromium browser with live screen streaming, Git Smart-HTTP/SSH credential brokers, and SSRF egress controls.
- **Multi-Agent Orchestration & Automation:** Subagent delegation (`delegate_task`), Kanban work boards with `CardWorkflowSaga` dispatchers, scheduled & event-triggered jobs, and standards-first **Mail & Calendar** (JMAP, IMAP, CalDAV, Google).
- **Knowledge, Memory & Extensibility:** Knowledge base with hybrid full-text + semantic search, `agentskills.io` skill packs, background `MemoryLearner` + People Cards, pluggable external memory (`Hindsight` / MCP external memory providers), MCP servers (Streamable HTTP & persistent `stdio` + registry catalog), Home Assistant, and an encrypted Vault.
- **Models, Voice & APIs:** Anthropic (with 4-breakpoint prompt caching), OpenAI / ChatGPT account sign-in, OpenRouter, Google Gemini, DeepSeek, Groq, Mistral, xAI, local models (Ollama, LM Studio), provider fallback chains, Voice TTS/STT (`/v1/audio/*` + channel voice notes), and an OpenAI-compatible `/v1/*` API with personal API keys.
- **Optional System / Transactional Email *(Wave 2C — implemented, opt-in, zero-config off by default; cleanly separate from user `MailCalendar`)*:** Optional `Person.Email`, one-click email invites, email verification (`PendingEmail`, single-use verification links, auto-verify on emailed invites & OIDC `email_verified`), verified-email password sign-in, self-service password/passkey recovery, security alerts, admin operational alerts, and optional offline email digest.
- **Day-0 Admin Onboarding *(Wave 2C — implemented)*:** Post-setup welcome checklist, LLM provider Test connection, automatic browser timezone capture at setup/registration, Org Settings (rename org), and starter Household/Generalist soul template.
- **Shared Lists, Jobs & Modular OAuth Integrations *(Wave 3A)*:** Shared Lists UI (`/lists` with live SignalR sync), full Jobs UI (create/edit cron & one-shot jobs with schedule preview, prompt inspection, and bounded run history), descriptor-driven OAuth Apps (`IOAuthConnectionKind` / `IOAuthAppCatalog` seam for modular per-person & admin OAuth connections — shipping with Google Mail/Calendar and GitHub), read-only/draft-only mail access modes, full email body on approval cards, and JMAP/CalDAV iTIP attendee invites.
- **MCP Hardening, Live Controls & OAuth 2.1 *(Wave 3)*:** MCP OAuth 2.1 (building on the modular OAuth seam), per-tool live enable/disable toggles without server restarts, self-healing reconnect with exponential backoff for flaky servers, `trust: untrusted` forced human approval (including read-only tools), invisible-Unicode sanitization on tool outputs, and schema-validated **MCP Elicitation** forms rendered inline in chat.
- **Unattended Guardrails & Inbound Webhooks *(Wave 3)*:** Hardened unattended code-ship guard floor blocking Git pushes to default/protected branches, PR merges, releases, and repo-write API calls during scheduled jobs, Kanban dispatches, and webhook runs by default (even with job `yolo` enabled, unless explicitly opted in); plus org-scoped inbound webhook triggers (`POST /api/webhooks/{slug}`) with timestamped HMAC signature verification, replay protection, and native GitHub/Linear payload validation routing directly into Arrival Jobs.
- **Prompt-Cache Lifecycle, Tiered TTL & Live HUD *(Wave 3B)*:** Per-thread prompt-cache TTL tracking (interactive 1h system+tools / 5m messages vs. background 5m tiers on default `api.anthropic.com`, with custom `baseUrl` safe fallback to 5m), `Retry-After` parsing across providers, and a live countdown HUD pill in the chat header.
- **Compaction Archival & Durable Subagents *(Wave 3B)*:** Sibling subagent prefix-cache sharing, byte-for-byte archival of compacted tool outputs to `ArtifactStore` with recall pointers, Wolverine/Marten-persisted `delegate_task` checkpoints for crash/rate-limit resumption, and a compact active-branch/PR status HUD for Git worktree subagents.
- **Jobs Inbox & Zero-Downtime Ops *(Wave 3C)*:** Unread **Jobs Inbox** for completed scheduled runs with one-click reply-to-continue into interactive chat, live hot-reload for Telegram/Discord/Slack channel configurations without restarting `core`, graceful in-flight turn draining on shutdown (`TurnDrainCoordinator`), and SSRF-guarded local Ollama/LM Studio model discovery (including keyless local `openai-compatible` providers) during onboarding and provider setup.
- **Memory, Knowledge & Skills Polish *(Wave 3C)*:** People Cards surfaced in the Memory UI, learned-memory export/import toggle in `MemoryPortability`, Skill create form + unified version diff viewer, and Knowledge chunk/embedding-status viewer with SSRF-guarded URL clipper.
- **Touch Boards, Storage & Admin Cost Governance *(Wave 3C)*:** Touch-friendly Boards drag/reorder + explicit Move sheet and human assignee/comment notifications, Admin Cost Governance (model dollar estimates, per-user attribution, spend caps/alerts, and unified Audit Log UI), optional S3-compatible `IArtifactFileStore` (SigV4 `HttpClient` opt-in while preserving `/data/artifacts` as zero-config default), and inbound/outbound Telegram, Discord, and Slack channel media (photos, PDFs, and agent-generated files).

---

## Planned / Up Next

### Wave 4 — Local Device Bridge, Enterprise Scale & Ecosystem Expansion

- **Opt-In Per-Person Local Device Bridge (`meshstead-node`):** Lightweight standalone companion daemon paired per-person over authenticated SignalR/WebSocket so a hosted or self-hosted agent can run local commands, read/edit local files, or drive a local screen (`device: "user"`) strictly inside that person's **private rooms only** (never shared rooms), preserving the Three Structural Security Walls with local-side `Off / Ask every time / Always allow` grant authority and secret stripping.
- **Mid-Task Private OTP & Vault Links on External Channels:** Post short-lived, single-user authenticated handoff links on Telegram, Discord, and Slack when an agent hits 2FA or a login wall so credentials and one-time codes never enter channel transcripts or LLM context.
- **Structured UI Cards / MCP Apps (`TurnPart`):** Constrained structured card contract allowing plugins and MCP servers to render interactive cards and widgets inline in chat without modifying `core` or `web/`.
- **Microsoft Teams Channel Adapter:** Native Teams integration with per-channel tool scoping.
- **Enterprise & SaaS Integrations:** Modular per-person SaaS connections via `IOAuthConnectionKind` / MCP (Notion, Linear, Atlassian, Figma).
- **Pluggable Remote Sandbox Backends:** Support for remote cloud sandboxes (Daytona, Modal, E2B) for Kubernetes and non-KVM cloud deployments.
- **Multi-Node Scaling:** External message broker and SignalR backplane support beyond single-instance `DurabilityMode.Solo` (paired with Wave 3's optional S3-compatible artifact storage).
- **SaaS Identity & Managed System Email:** Optional env-configured platform SMTP fallback (`Meshstead:SystemEmail:*`) for hosted workspaces without custom SMTP, paired with an opt-in `Meshstead:Identity:RequireVerifiedEmail` policy toggle (preserving zero-config defaults for self-hosters).
