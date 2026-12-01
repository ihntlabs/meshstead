# Meshstead Roadmap

## State

- **Live on APPSVR2:** Deploy 39 (`c4c34da`, basic and private memories, PR #244). Test data on APPSVR2 is disposable.
- **Merged on `dev`, not yet deployed:** Provider fallback chain (PR #247, `46f8d28`), Web Push design docs (`feat/delivery`, PR #249).

## Cleanup Phases (Active)

1. **Phase 1 — Drop container sandbox backend & doc bloat:** Remove `Meshstead.Sandbox.Containers`, `Meshstead.Sandbox.Containers.Tests`, Podman compose/scripts, `docs/superpowers/`, `docs/handoff/`, and stale memory-debate docs. Keep `microvm` as the sole workspace backend (`auto` disables workspaces gracefully without `/dev/kvm`).
2. **Phase 2 — Simplify access & collapse taint lattice ("Access follows the speaker"):**
   - Replace the 7-layer taint/visibility machinery (`TagRules`, `WorkspaceTaint`, `TurnOutputs` invisible messages, `ReadOutside`/`SeenUrls` taint, `SkillSpecifics` regex splitting, `SkillReach` room locking, `MemoryReach`/`Basic`/`KnownTo`) with one plain model:
     - **Rooms** govern who reads chat history.
     - **Access follows the speaker:** when a user speaks, the agent can use that user's personal workspace `(speaker, agent)`, connections, personal skills, and personal memories (plus room/org-shared items), with optional one-way person sharing.
     - **Per-room `AllowPersonalAccess` toggle** (off for guest/untrusted rooms) + speaker attribution + owner-routed approvals for external mutations.
     - **Self-learning guardrail:** `SkillReviewer` saves auto-learned skills as **Personal** (never auto-published org-wide); `AllowPersonalAccess = false` rooms do not write to personal memory/skills.
3. **Phase 3 — Prune brittle & redundant tests:** Trim the oversized test suite (e.g., prose-pinning `PromptBuilderTests` and redundant `Web.Tests`) to fast, high-signal coverage around auth, persistence, approvals, SSRF/egress, and core agent loops.

## Hermes Parity (In Order)

1. **Provider fallback chain:** Merged (PR #247), pending deploy.
2. **Delivery to a person:** Core delivery + Web Push, job `yolo` mode, quiet hours, channel contract + link codes, and Telegram adapter.
3. **Live workspace web preview:** Preview apps running inside microVMs over a separate preview host/origin without leaking Meshstead cookies.
4. **Outside services allow-list + credential-injecting egress guard:** Let small services run as workspace skills/scripts without exposing tokens to the guest.
5. **Mail and calendar:** Standards first (JMAP, IMAP, CalDAV), then Google; general arrival trigger for jobs (morning brief, mail triage/sweep).
6. **Home Assistant tools:** Add tools, connect flow, and sensitive-action approvals to `Meshstead.Plugins.HomeAssistant`.
7. **Shared-room jobs:** Scheduled jobs targeting shared rooms.
8. **MCP client & browser:** Core MCP client + browser automation over MCP with per-person profiles and approvals.
9. **Search past conversations:** `session_search` across visible threads.
10. **Agent teams & work board:** Card-based delegation with owner authority, step/token budgets, and tracker/coding-agent plugins.
11. **Voice, devices, and remaining adapters:** OpenAI-compatible device endpoint, voice/TTS/STT, Discord/Teams adapters as needed.
