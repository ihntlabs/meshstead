# Memory reach Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: superpowers:executing-plans. Steps use checkbox (`- [ ]`) syntax.

**Goal:** An admin can set the installation's memory reach to "Everyone here": then anything people tell an agent can be used by that agent in any chat with anyone in the installation.

**Architecture:** One org setting, `Organization.MemoryReachEveryone` (false by default, so existing orgs keep today's rules), carried on `OrgSnapshot`. When it is on, recall and notes take every home of the org for the turn's agent and admit a memory when its sources still exist (learned) or its tag rules pass (notes); nothing is marked private because of memory. An admin page section sets it.

**Spec:** `docs/superpowers/specs/2026-11-25-agent-memory-design.md`, new section "Memory reach" (amended 2026-11-26).

**Reviewed:** Codex (2026-11-26), all taken: editing and sharing a note between agents stay its owner's (the PUT checks the owner, not the widened list); a deleted chat's frozen facts keep their frozen audience in both reach modes (the keep-facts plan's rule wins); `memory_search` reads notes and facts after the embedding wait, under the refreshed setting; `memory_save`'s duplicate check stays in the chat's own scope; wide recall of notes uses the exact agent.

## Global Constraints

- Config-free: stored on `Organization`, set at `PUT /api/admin/memory-reach {"everyone": bool}` (admin only, 400 when `everyone` is missing, one `OrgAudit` row on a change, as `PutWorkspaceNetwork`), read back in the admin settings view the Sandbox/Search pages use.
- Copy, exact: section "Memory reach"; options "Where it was said" (hint: "An agent uses what it learned only with people who could read where it was said.") and "Everyone here" (hint: "Anything people tell an agent can be used in any chat with anyone in this installation. Choose this only if no one here keeps things from each other.").
- Under "Everyone here": candidates are every learned memory and note of the org for `ctx.Agent` (each agent's memory stays its own); a learned memory is admitted when every source message still exists in an open chat; a note when its tag rules pass for the audience (`VisibilityPolicy` tags only, not its scope); `readPrivate` is not set by memory. Off the record, tagged messages never being sources, and secret scrubbing are unchanged. Notes count only when `Agent == ctx.Agent` (exact; not `AllAgents`, not the room-notes rule). A frozen fact (`KnownTo`, keep-facts plan) keeps its frozen audience here too. Settings lists every memory of the org to everyone; anyone may forget any; only a note's owner edits it or shares it between agents. `memory_save`'s duplicate check stays in the chat's own scope. Learning itself is unchanged.
- Under "Where it was said": nothing changes; the hidden-source test runs in this mode only.

---

### Task 1: the setting and recall under it

**Files:**
- Modify: `src/Meshstead.Core/Orgs/Organization.cs` (`MemoryReachEveryone`), `src/Meshstead.Core/Orgs/OrgSnapshot.cs` (`bool MemoryReachEveryone = false`) and where the snapshot is built, `OrgAuditKind` (two kinds)
- Create: `src/Meshstead.Web/Admin/PutMemoryReach.cs`
- Modify: `src/Meshstead.Core/Memories/LearnedStore.cs` (`HomesFor`, `UsableAsync`, `ListForAsync`, `FindUsableFor*`), `src/Meshstead.Core/Memories/MemoryStore.cs` (`UsableAsync`, `ListForAsync`), `src/Meshstead.Agent/Turns/DecideNextHandler.cs` (`readPrivate`)
- Test: `tests/Meshstead.Web.Tests/Memories/MemoryReachTests.cs`, `EndpointAuthorizationTests`

- [ ] **Step 1: Write the failing tests:**
  - `everyone_here_lets_an_agent_use_what_anyone_told_it_anywhere`: with the switch on, Amanda's private fact learned by jules is given to a turn in Jeff's private chat with jules and in room G, and the reply is not narrowed; scout is given none of it, nor jules's notes; Amanda cannot edit or share Jeff's note (404) but can forget it. With it off again, Jeff's private chat is not given Amanda's fact.
  - `only_an_admin_sets_memory_reach`: a member gets 403; an admin's PUT is 204 and leaves one audit row; a body without `everyone` is 400.
- [ ] **Step 2: Run; expected FAIL.**
- [ ] **Step 3: Implement** the Global Constraints.
- [ ] **Step 4: Run; expected PASS**, then `--filter "FullyQualifiedName~Memories"`.
- [ ] **Step 5: Commit** `feat: memory reach, where it was said or everyone here`.

### Task 2: the admin page

**Files:**
- Modify: the admin settings page that holds the workspace-network switch (`web/src/features/admin/pages/SandboxPage.vue` or its settings sibling), `web/src/features/admin/api.ts`
- Test: the page's spec in `web/tests/`

- [ ] **Step 1: Write the failing test:** the section shows both options with the exact copy, the current value selected; choosing "Everyone here" asks to confirm with its hint text, then PUTs `{everyone: true}`.
- [ ] **Step 2: Run; expected FAIL.**
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run; expected PASS**, then the full Web, Core and Vue suites.
- [ ] **Step 5: Commit** `feat: set memory reach in Admin`.

## Review Focus

1. Turning it off again: the next step's snapshot is the narrow one; nothing cached carries the wide reach.
2. A person removed from the org: their messages' facts still exist (sources exist) and stay usable under "Everyone here", as a person's words stay in a chat; their own Settings is gone with them.
