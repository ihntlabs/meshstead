# Meshstead Roadmap

## State

- **Live on APPSVR2:** Deploy 48 (`8d60f35f`, job & chat yolo mode, web slash command menu, and Telegram `/yolo`; pre-deploy backup `/srv/porchlight/backups/meshstead-pre-8d60f35f.dump`). Test data on APPSVR2 is disposable.
- **Merged on `dev` (pending deploy):** Live workspace web preview (`feat/live-workspace-preview`; requires rebuilding microVM guest image via `deploy/vm/build-images.sh` for `GuestWire.Version = 2`), `session_search` across visible conversations (`feat/session-search`), and Home Assistant tools with sensitive-action approvals (`feat/home-assistant-tools`). Earlier: Provider fallback chain (PR #247), Slices 1–3 + idiomatic Wolverine/Marten pass (PRs #250–#258), Core Delivery + Web Push (PR #259; quiet hours deferred out of MVP), Channel contract + link codes + Telegram adapter (PR #260), Telegram UX + private-chat topics + streaming drafts + per-agent bots (PR #261), dedicated `Settings → Channels` UI (PR #262), Channels left-rail layout (PR #263), Telegram reply fallback fix (PR #264), and job & chat yolo mode with web slash command menu and Telegram `/yolo` (`8d60f35f`).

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
3. **Live workspace web preview:** Merged on `dev` (pending deploy; `feat/live-workspace-preview`). Preview apps running inside microVMs over a separate preview host/origin without leaking Meshstead cookies (requires rebuilding microVM guest image for `GuestWire.Version = 2`).
4. **Outside services allow-list + credential-injecting egress guard:** Let small services run as workspace skills/scripts without exposing tokens to the guest.
5. **Mail and calendar:** Standards first (JMAP, IMAP, CalDAV), then Google; general arrival trigger for jobs (morning brief, mail triage/sweep).
6. **Home Assistant tools:** Merged on `dev` (pending deploy; `feat/home-assistant-tools`). Added `ha_list_entities`, `ha_get_state`, and `ha_call_service` with sensitive-action approvals to `Meshstead.Plugins.HomeAssistant`.
7. **Shared-room jobs:** Scheduled jobs targeting shared rooms.
8. **MCP client & browser:** Core MCP client + browser automation over MCP with per-person profiles and approvals.
9. **Search past conversations:** Merged on `dev` (pending deploy; `feat/session-search`). Added `session_search` across visible threads through `IConversationReader`.
   - **Multi-room UX friction cleanups (planned):**
     - **Open-to-org shared rooms:** Room-scoped `"Everyone in org"` option so new org members join open rooms automatically and cross-room recall stays seamless while invite-only rooms stay firewalled.
     - **Preview-before-share (private chat → shared room):** Let a person privately inspect matched personal-chat snippets and explicitly share chosen excerpts into a shared room (avoiding blind-approval oversharing).
10. **Agent teams & work board:** Card-based delegation with owner authority, step/token budgets, and tracker/coding-agent plugins.
11. **Voice, devices, and remaining adapters:** OpenAI-compatible device endpoint, voice/TTS/STT, Discord/Teams adapters as needed.
