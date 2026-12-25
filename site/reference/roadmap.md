# Roadmap

Meshstead `v0.1.0` ships a complete self-hosted multi-user agent platform with three structural security walls, isolated workspaces, local device bridging, and out-of-process messaging bridges.

![Work boards in Dusk Dark theme](/screenshots/boards-agents-dusk-dark.png)

## Shipped in `v0.1.0`

### Identity, spaces & everyday chat
- Passkeys/WebAuthn (multi-passkey management, remove password, active sessions, CLI `recovery-invite`), rate-limited passwords, and OIDC/SSO.
- Private 1-on-1 rooms, shared rooms, full-text message & thread search (`Cmd/Ctrl+K`), pagination, ZIP transcript exports, manual Light/Dark/System theme override (Garden & Dusk themes), offline PWA shell, Web Push, and Web Share Target (`/share`).
- Deactivation enforcement across channels, notifications, jobs, and SignalR sessions; cost governance, spend caps/alerts, and unified Audit Log.

### Workspaces, sandboxes & external agents
- Cloud Hypervisor KVM microVMs (Linux `x86_64`), unprivileged container sandboxes with hardlink checkpoints, live isolated-origin previews, built-in Playwright Chromium browser with durable scoped profiles & Record-to-Skill, and programmatic tool calling (`http://tools.meshstead.internal`).
- `meshstead-node` NativeAOT companion & Tauri 2 desktop tray app with `--clone` isolated Git clones, `device_cua` desktop automation, Local App MCP presets (Blender, Godot, Unity, FreeCAD, Ableton), headless `--profile lan-bridge` (Home Assistant & LAN MCP), and `--profile workspace-host`.
- Stdio ACP coding agents (`claude-code`, `hermes`, `codex`, `gemini-cli`, `opencode`, `copilot`), agentless `ssh://` targets, and HTTP A2A v1.0 peers.

### Models, routing & lean harness
- Anthropic (4-breakpoint caching + tiered TTL HUD), OpenAI/ChatGPT, native Google Gemini (`ThoughtSignature` + thinking effort), OpenRouter, DeepSeek, Groq, Mistral, xAI, Ollama, and LM Studio.
- Slim harness (`PlatformPrompt <= 1,500` tokens, starter agent `<= 4,500` tokens), unified `tool_search` folding, reasoning effort pill, nested `AGENTS.md`, Pre-Completion Verifier, and live turn checklists.
- Local-first verification-gated routing (`ModelRoutingPolicy`), decoupled escalation model slot, one-click escalate/retry, `ask_advisor`, subagent `model_tier`, and opt-in System-One `IDecisionClassifier` (Gemini Decisions / Jev).

### Channels, extensions & security custody
- Native **Telegram**, **Discord**, and **Slack** bots with live hot-reload, plus HMAC-SHA256 signed **`bridge-v1`** HTTP bridges (Matrix, Signal, WhatsApp, Teams, custom).
- Opt-in first-party modules (`home_assistant`, `github`, `mail_calendar` with `DefaultEnabled = false`), Portable Extension Packs (`linear`, `notion`, `playwright`, `context7`), capability disclosure, sandboxed dry-run vetting, `ui-card` v1 with `cardKey` updates, and SEP-1865 `mcp-app` v1 widgets.
- Host-bound `meshstead_sec_*` placeholder injection, interactive egress approvals, and lazy single-flight OAuth token auto-refresh (`ConnectionTokenRefresher`).
- Kanban work boards (`CardWorkflowSaga`), Shared Lists, Persistent Meshstead Apps (`/apps`, Private/Group/Everyone sharing, `5 MiB` multi-file bundling, isolated `256 MiB` per-app SQLite DB, `500 MiB` / `250` files / `15 MiB` per-file storage configurable via `Meshstead:Apps:*` / `Meshstead__Apps__*`, Shared Lists bridge, clickable launch cards, `app_publish`/`app_sql_*`/`app_get_bundle` tools), Jobs Inbox, inbound HMAC webhooks, and optional system/transactional email.

## Planned next

- **Mid-task private OTP and Vault links on external channels:** single-user handoff links on Telegram, Discord, and Slack when an agent hits 2FA or a login wall so codes never enter transcripts or LLM context.
- **Native Microsoft Teams adapter:** dedicated Teams integration with per-channel tool scoping.
- **More SaaS OAuth integrations:** additional per-person connections via `IOAuthConnectionKind` / MCP (Notion, Linear, Atlassian, Figma).
- **Pluggable external sandbox drivers (`ISandboxRunner`):** minimal driver contract alongside adapters for Kubernetes, Daytona, Modal, E2B, and opt-in Docker Sandboxes (`sbx`).
- **`ARM64` Cloud Hypervisor microVMs:** extend zero-account KVM microVMs to Linux `ARM64` (Raspberry Pi 5, ARM VPSes, Apple Silicon Linux VMs).
- **Multi-node scaling:** external message broker and SignalR backplane beyond single-instance `DurabilityMode.Solo`, paired with optional S3-compatible artifact storage.
- **Managed system email and verified-email policy:** optional platform SMTP fallback (`Meshstead:SystemEmail:*`) and opt-in `RequireVerifiedEmail` toggle for hosted deployments.
