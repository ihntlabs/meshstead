# Meshstead Roadmap

## State

- **Live on APPSVR2:** Deploy 52 (`663f713b`, PR #269 Roadmap 4b Sealed Secrets `Settings → Secrets` + per-job secret grants; pre-deploy backup `/srv/porchlight/backups/meshstead-pre-663f713b.dump`). Test data on APPSVR2 is disposable.
- **Merged on `dev`, live on APPSVR2:** Provider fallback chain (PR #247), Slices 1–3 + idiomatic Wolverine/Marten pass (PRs #250–#258), Core Delivery + Web Push (PR #259; quiet hours deferred out of MVP), Channel contract + link codes + Telegram adapter (PR #260), Telegram UX + private-chat topics + streaming drafts + per-agent bots (PR #261), dedicated `Settings → Channels` UI (PR #262), Channels left-rail layout (PR #263), Telegram reply fallback fix (PR #264), job & chat yolo mode (`8d60f35f`), Deploy 49 (`26796ee9`: live workspace preview, `session_search`, and Home Assistant tools), Deploy 50 (`4f9153c8`, PR #265: service connections UI/API for non-Git plugins + localhost/Caddy preview self-hosting improvements), UX clean-up pass (PR #267: inline passkey re-auth for Add Password, resizable preview panel, collapsed remembered lines), Deploy 51 (`f9662914`, PR #268: three-tier workspace network allow-list), and Deploy 52 (`663f713b`, PR #269: Sealed Secrets store + per-command injection + job grants).

## Cleanup Phases (Completed)

1. **Phase 1 — Drop container sandbox backend & doc bloat:** Completed (PR #250). MicroVM-only sandbox backend (`auto` disables workspaces gracefully without `/dev/kvm`).
2. **Phase 2 — Simplify visibility, memories, and per-agent room workspaces:** Completed (PRs #251–#258).
   - Rooms govern chat history; `Scope` alone governs visibility (`StepWithholding` retained for mixed-room privacy).
   - Removed tag rules, workspace taint, `ReadPrivate`/`TurnOutputs`, outside-content taint, `SkillSpecifics`/room notes, `MemoryReach`/`Basic`/`KnownTo`, dead `SharedWith`/`VisibilityPreset`, and redundant wire/guest-shim tests.
   - Shared rooms now give each listed agent its own persistent workspace (`r-{room}-{agent}`).
   - Audited and cleaned up Wolverine/Marten endpoints and handlers (A-frame/declarative persistence and batched queries).

## Hermes Parity (In Order)

1. **Provider fallback chain:** Completed (PR #247, live on APPSVR2).
2. **Delivery to a person:**
   - Core delivery + Web Push (`Job.Notify`, PWA manifest/worker, VAPID + RFC 8291, SignalR visibility presence): Completed (PR #259, live on APPSVR2). Quiet hours deferred out of MVP.
   - Channel contract + link codes + Telegram adapter (`Meshstead.Channels.Telegram`, link codes, multi-channel fan-out, inbound DMs/commands/swipe-reply/approvals): Completed (PR #260, live on APPSVR2).
   - Telegram UX polish, private-chat topics, `sendMessageDraft` streaming, default agent switching, and optional per-agent Telegram bots: Completed (PR #261, live on APPSVR2).
   - Job & chat `yolo` mode (web slash command menu + Telegram `/yolo`): Completed (`8d60f35f`, live on APPSVR2).
3. **Live workspace web preview:** Completed (Deploy 49, `26796ee9`, live on APPSVR2 with `GuestWire.Version = 2` microVM root image; activates once `MESHSTEAD_PREVIEW_URL` and Traefik preview routing are set). Preview apps running inside microVMs over a separate preview host/origin without leaking Meshstead cookies.
4. **Outside services allow-list + credential-injecting egress guard:** Let small services run as workspace skills/scripts without exposing tokens to the guest.
   - **4a — Three-tier workspace network allow-list:** Completed (Deploy 51, `f9662914`, PR #268, live on APPSVR2). Added `Full` / `Allow-list` / `Off` modes with curated presets (`packages`, `github`, `containers`) and custom domain/wildcard rules in **Admin → Sandbox**.
   - **4b — Sealed Secrets (`Settings → Secrets` + per-job grants):** Completed (Deploy 52, `663f713b`, PR #269, live on APPSVR2). Store named API tokens and username/password credentials sealed at rest, inject env vars ephemerally per command (`terminal` / `execute_code`, SandboxProtocol v9), scrub output and hostnames, gate usage behind interactive approvals or per-job grants for unattended scheduled sweeps, and surface only names/descriptions to agents. *(Optional zero-trust plain-HTTP header injection deferred until an enterprise deployment needs it.)*
5. **Mail and calendar:** Standards first (JMAP, IMAP, CalDAV), then Google; general arrival trigger for jobs (morning brief, mail triage/sweep).
6. **Home Assistant tools:** Completed (Deploy 49 `26796ee9`, wired into **Settings → Connections** in Deploy 50 `4f9153c8` / PR #265; live on APPSVR2). Added `ha_list_entities`, `ha_get_state`, and `ha_call_service` with sensitive-action approvals to `Meshstead.Plugins.HomeAssistant` and `/api/me/connections` UI support.
7. **Shared-room jobs:** Scheduled jobs targeting shared rooms.
8. **MCP client & browser:** Core MCP client + browser automation over MCP with per-person profiles and approvals.
   - **Plugin boundary & org-level enablement (planned):**
     - **Org-level plugin toggles:** Keep first-party plugins (`home_assistant`, `github`, future `mail`/`calendar`) bundled in the single image for zero-friction self-hosting, but allow admins to enable/disable plugins per org so disabled plugins are hidden from **Settings → Connections** and **Admin → Agents** (letting corporate installs hide Home Assistant and non-developer installs hide Git without parallel copy packs).
     - **First-party plugins vs MCP boundary:** Reserve built-in C# `IMeshsteadPlugin`s for integrations that need deep core plumbing (credential-brokered Git, arrival-triggered Mail/Calendar, curated homelab Home Assistant); route corporate SaaS and long-tail integrations through MCP and the credential-injecting egress guard.
9. **Search past conversations:** Completed (Deploy 49, `26796ee9`, live on APPSVR2). Added `session_search` across visible threads through `IConversationReader`.
   - **Multi-room UX friction cleanups (planned):**
     - **Open-to-org shared rooms:** Room-scoped `"Everyone in org"` option so new org members join open rooms automatically and cross-room recall stays seamless while invite-only rooms stay firewalled.
     - **Preview-before-share (private chat → shared room):** Let a person privately inspect matched personal-chat snippets and explicitly share chosen excerpts into a shared room (avoiding blind-approval oversharing).
     - **Collapse / de-clutter multi-agent `"remembered:"` lines:** Completed (Deploy 51, `92ef9085`, PR #267, live on APPSVR2). Collapsed multi-agent `"<Agent> remembered: ..."` notices in the chat stream.
10. **Agent teams & work board:** Card-based delegation with owner authority, step/token budgets, and tracker/coding-agent plugins.
11. **Voice, devices, and remaining adapters:** OpenAI-compatible device endpoint, voice/TTS/STT, Discord/Teams adapters as needed.
