# Meshstead Roadmap

## State

- **Live on APPSVR2:** Deploy 59 (`7b93ee9a`, PR #277 workspace SSH/non-443 LAN & external egress, `POST /api/admin/network`, chat-proposed `network_allow_endpoints`, `SSH key` secrets + ephemeral `0600` keygen/materialization, and rebuilt microVM `root.img` with `openssh-client` + `ssh`/`scp` wrappers, plus PR #276 stdio scope note over Deploy 58 `8b725b49` / PR #275; pre-deploy backup `/srv/porchlight/backups/meshstead-pre-7b93ee9a.dump`). Test data on APPSVR2 is disposable.
- **Merged on `dev`, live on APPSVR2:** PRs #247–#277 — provider fallback chain, visibility/memory cleanup + per-agent room workspaces, Core Delivery + Web Push, Telegram channel + topics + streaming drafts + per-agent bots, job & chat `yolo` mode, live workspace preview, `session_search`, Home Assistant plugin + service connections UI, 3-tier workspace network allow-list, Sealed Secrets + per-command injection + job grants, Streamable HTTP MCP client + org plugin toggles, sandboxed `stdio` MCP runner + registry catalog + agent MCP management tools, and workspace SSH/non-443 egress + SSH key secrets.

## Product Direction & Architectural Principles

> Full parity matrix, codebase audit, 2026 harness research synthesis, and Keep/Freeze/Unwind rationale: [2026-12-03 Hermes Parity & Harness North Star](research/2026-12-03-hermes-parity-and-harness-north-star.md).

**Positioning:** Meshstead is the clean, self-hosted, multi-user Hermes alternative in .NET — a **60-second `docker compose up`** on Windows/WSL, Mac (Apple Silicon), ARM/Pi, or any cheap non-KVM VPS for home hobbyists and small teams, scaling cleanly to **hardware-isolated KVM microVMs and company SSO/integrations** on Linux servers.

If a security or isolation feature makes the personal/small-team happy path materially harder and is not one of the three structural walls below, we do not build it.

**Three Structural Security Walls** *(stop adding policy hoops beyond these):*
1. **Identity & Scope Wall (`core`):** Per-person authentication, scoped rooms/memories/`session_search`, and scoped personal credentials (`ApprovalAuthority`).
2. **Execution Isolation Wall (`sandbox`):** Agents never run on the host or touch Postgres, LLM API keys, or `core` data. Two tiers behind `ISandboxRunner`:
   - **Container** *(default everywhere)*: in-sandbox workspace directories inside the isolated `sandbox` container for personal/trusted-team installs (Windows/WSL2, Mac, ARM, non-KVM VPS).
   - **MicroVM** *(auto/opt-in on Linux KVM)*: Cloud Hypervisor per-workspace kernel isolation when `/dev/kvm` is present.
3. **Credential Custody Wall (`core`):** Platform secrets and other people's credentials stay in `core`, never exposed to shared workspaces.

**Harness Discipline (2026 agent harness lessons):**
- **Decoupled Session / Harness / Hands:** Marten event store (Session) + Wolverine stateless turn handlers (Harness) + `ISandboxRunner` (Hands) already matches the industry's decoupled reference model. Keep this core intact.
- **Minimal, High-Leverage Primitives:** Invest in context engineering (prompt caching, tool-output pruning, MCP tool-search folding) and daily-driver agent primitives (`edit_file`, `search_files`, background `process`, multimodal input, `delegate_task`) rather than brittle regex policers or bespoke protocol sprawl.

## Keep, Freeze, Unwind

### Keep & Invest In
- Decoupled Marten (Session) + Wolverine (Harness) + `ISandboxRunner` (Hands) architecture.
- First-class multi-user Org / Person / Room / Agent scoping and `ApprovalAuthority`.
- Automatic background `MemoryLearner` + People Cards, `SkillReviewer`, and room-scoped `session_search`.
- Web Push PWA + Telegram UX (topics, streaming drafts, per-agent bots), per-turn workspace checkpoints, and isolated-origin live workspace preview.

### Freeze *(Working on APPSVR2 — Maintenance / Bug Fixes Only)*
- **Cloud Hypervisor microVM engine** (`Meshstead.Sandbox.MicroVm`, `Meshstead.GuestAgent`, `deploy/vm/*`) — keep as the finished Hardened KVM tier; no more speculative `SandboxProtocol` or `GuestWire` expansion.
- **Host egress relay & 3-tier allow-list** (`Meshstead.Tools/Egress`), **Git Smart-HTTP credential broker** (`Meshstead.Tools/Git`), and **Sealed Secrets per-command injection** (`Meshstead.Tools/Secrets`).
- **Deferred / dropped security experiments:** no zero-trust plain-HTTP header-injection proxy, no additional taint/provenance layers, and no expanding custom CLI wrapper shims.

### Unwind / Simplify *(Phase 3)*
- **One-shot killed `stdio` MCP runner (`McpStdioClient` + separate `m-{org}-{slug}` microVM cold-start per call):** breaks stateful MCPs (including featured Playwright Browser), adds cold-start latency, and isolates MCPs from workspace files. Replace with persistent long-lived `stdio` sessions (idle reaper + reconnect circuit breaker) or a persistent stdio-to-HTTP runner.
- **20-page Settings/Admin firewall UX (`web/src/app/settingsNav.ts`):** consolidate the 10 personal + 10 admin pages into ~7–8 coherent screens (merge *Sandbox + Network + Network activity* → **Workspace & Network**; *Connections + Integrations + Secrets* → **Integrations & Credentials**; fold *Always allowed* → **Safety & Approvals**).
- **Brittle CLI regex policing (`DangerousCommands.cs`):** trim to catastrophic hardline floors (`delete-all`, `fork-bomb`, `force-push`, `delete-remote`, `gh-delete-repo`, `gh-public`, `settings-file`); stop maintaining fragile `gh api` GraphQL / flag-cluster regex sprawl.
- **Deployment & README bloat:** remove the stale *"The container backend (frozen)"* section from `README.md`, trim `README.md` (currently 1,381 lines) to a ~150-line hobbyist quickstart, move deep Linux/KVM ops detail into `docs/`, and eliminate mandatory `sudo deploy/setup.sh` / `.env` / `deploy/keys.sh` / UID `10002` friction from default `deploy/compose.yaml`.

## Roadmap (In Order)

### Phase 3 — Easy Self-Hosting, Working Playwright & Daily-Driver Harness *(Active)*
- **3a. Portable In-Sandbox Container Backend (`ISandboxRunner`):** *(In progress)* Run workspace commands directly inside the already-isolated multi-arch `sandbox` container (`/workspaces/<key>`, hardlink checkpoints `cp -al`, loopback port preview). Auto-selection: `MicroVm` (when `/dev/kvm` + VM kit ready) → `Container` (default everywhere else: Windows/WSL2, Mac Apple Silicon, ARM/Pi, Synology, non-KVM VPS) → `None` only when explicitly disabled. Show a clear UI isolation badge (`Container (shared kernel — personal / trusted team)` vs `MicroVM`).
- **3b. Zero-Config First Boot, GHCR Images & Docs Trim:** Default `Meshstead:PublicUrl` to `http://localhost:8780`, auto-generate internal tokens and the secrets key in `/data` when no external mount is provided, switch default `deploy/compose.yaml` to standard Docker named volumes, publish multi-arch (`amd64` + `arm64`) images to GHCR, and slim `README.md` to a single-file `docker compose up -d` quickstart (keeping `deploy/setup.sh` + `compose.microvm.yaml` documented under `docs/` for KVM servers).
- **3c. Persistent `stdio` MCP Runner & Working Playwright Browser:** Unwind the one-shot per-call `McpStdioClient` + `m-{org}-{slug}` design; keep `stdio` MCP processes persistent across tool calls with an idle timeout and reconnect circuit breaker; verify Playwright Browser end-to-end (`navigate` → `click` → screenshot).
- **3d. Daily-Driver Coding & Harness Upgrades:** Native Anthropic provider with explicit 4-breakpoint prompt caching; zero-LLM old-tool-output pruning before full LLM compaction; raise/remove the 60-step cap (`DefaultMaxSteps`) in favor of configurable step/time/token guards; deferred MCP tool-search folding (`tool_search`) for large MCP catalogs; `edit_file` (targeted patch), `search_files` (ripgrep/glob), and persistent background `process` tool (dev servers, long builds, `notify_on_complete`); multimodal chat uploads (`DataContent`); workspace `AGENTS.md`/`CLAUDE.md`/`.meshstead.md` auto-discovery and `/skill` slash commands.

### Phase 4 — Personal Hermes Cutover *(Coding, Mail/Cal, Kanban & UX Cleanup)*
- **4a. Mail & Calendar + Arrival Triggers:** Standards first (JMAP, IMAP, CalDAV), then Google; event/arrival trigger for jobs (morning brief, mail triage/sweep).
- **4b. Subagent Delegation (`delegate_task`) & Kanban / Task Operations:** Spawn isolated child turns (clean context, intersected toolsets, configurable step budget) with durable Wolverine/Marten completion injection, plus a work board / card-based task flow where coordinator agents (e.g., Jules) assign and review cards across builder and QA agents.
- **4c. Settings/Admin UX Consolidation & Approval Hygiene:** Consolidate the 20 Settings/Admin nav pages into ~7–8 coherent screens; simplify `DangerousCommands.cs` to catastrophic floors; keep private-workspace egress defaulting to open internet (SSRF floor only) with allow-lists strictly opt-in.
- **4d. Shared-Room Jobs & Multi-Room UX:** Scheduled jobs targeting shared rooms; optional "deny and carry on" overnight job mode (alternative to parking on cards); open-to-org `"Everyone in org"` shared rooms; private-to-shared preview-before-share excerpts.

### Phase 5 — Parked & Growth Wedges *(Deferred While Cutting Over Personal/Dev Workflows)*
- **Parked on Hermes for now:** **Jibo** (voice/TTS/STT + OpenAI-compatible `/v1/*` device endpoint) and **Teams / Atlas** (Microsoft Teams adapter + strict per-channel tool scoping).
- **Company / Team Adoption Wedge:** OIDC/SSO sign-in (standard ASP.NET Core `AddOpenIdConnect` for Entra ID / Okta / Google Workspace), Slack & Microsoft Teams channel adapters, MCP OAuth 2.1 + per-person SaaS tokens (Notion, Linear, Atlassian, Figma), pluggable remote sandbox backend (Daytona/Modal/E2B for Kubernetes/cloud without KVM).
- **Power-User Ecosystem Wedge:** OpenAI-compatible `/v1/chat/completions` + `/v1/responses` API endpoint (IDEs/devices), Discord adapter, voice/TTS/STT, pluggable external memory provider interface (e.g., Hindsight/Honcho), `agentskills.io` pack import/export.
- **Inline Vault / Secure Form Credential UX:** Grokbot-style inline chat credential cards (`Vault · Secure form`) that save user logins directly into `core` Sealed Secrets (LLM-blind) and perform origin-bound blind form-filling in browser automation — see [Inline Vault & Blind-Fill UX Note](research/2026-12-03-inline-vault-secure-form.md).

## Completed History

- **Cleanup Phases 1–2 (PRs #250–#258):** Dropped the legacy rootless-Podman container backend and pruned stale handoff docs; simplified visibility to `Scope` + `StepWithholding` (removing tag rules, taint, `ReadPrivate`/`TurnOutputs`, `SkillSpecifics`, `MemoryReach`/`Basic`/`KnownTo`, and `SharedWith`/`VisibilityPreset`); added per-agent room workspaces (`r-{room}-{agent}`); audited Wolverine/Marten persistence.
- **Completed Capabilities (PRs #247, #259–#277, live on APPSVR2):**
  - Provider fallback chain (PR #247).
  - Core Delivery + Web Push PWA (PR #259), Channel contract + link codes + Telegram adapter (PR #260), Telegram UX + topics + `sendMessageDraft` streaming + per-agent bots (PR #261), Settings/Admin Channels UI & layout (PRs #262–#264), and job/chat `yolo` mode (`8d60f35f`).
  - Live workspace web preview (`26796ee9`), `session_search` (`d825b5d5`), and Home Assistant plugin + service connections UI (PR #265).
  - UX clean-up pass: inline passkey re-auth, resizable preview panel, and collapsed `"remembered:"` lines (PR #267).
  - Three-tier workspace network allow-list (PR #268), Sealed Secrets + per-command injection + job grants (PR #269), and workspace SSH/non-443 egress + chat network proposals + SSH key secrets (PR #277).
  - Streamable HTTP MCP client + org plugin toggles (PR #270), Integrations presets/UX (PR #271), sandboxed `stdio` MCP runner + JSON importer (PR #272), MCP registry catalog + agent MCP management tools (PR #273), MCP egress + plain env vars (PR #274), rich registry metadata & hints (PR #275), and stdio scope notes (PR #276).
