# Skill Grouping, Explicit Retirement & Cross-Agent Shared Library

**Date:** 2026-12-08  
**Branch / Scope:** `feat/shared-skills` (Meshstead Core, Web, Agent, and Settings UI)  
**Status:** Reviewed via Codex CLI (`gpt-6.2-sol`) — ready for `/swarm` implementation

---

## 1. Problem Statement & Root Cause

### 1.1 Duplicate Skill Cards in Settings UI
On `Settings → Knowledge, Memory & Skills → Skills` (`web/src/features/settings/pages/SkillsPage.vue`), a promoted skill can appear multiple times for the same agent (e.g., `delegated-artifact-qa` appearing 3×: `Private thread · shared across all CodeWriter threads`, `In Group Chat · shared across all CodeWriter threads`, and `In all CodeWriter threads`).

This happens for two reasons:
1. **`SkillStore.Share` (`src/Meshstead.Core/Skills/SkillStore.cs:464-494`) keeps the room skill live:** Promoting a `room:<guid>` skill creates or updates a `reach = "agent"` `Skill` document and sets `source.SharedVersion = source.Version`, while leaving the `room:<guid>` `Skill` document live (`DeletedAt == null`).
2. **Flat listing (`SkillStore.ListForViewerAsync` + `SkillsPage.vue:236-248`):** `ListForViewerAsync` returns all live heads the viewer can see, and `SkillsPage.vue` renders one full card per `SkillRow` with no grouping by `name`.

### 1.2 Runtime Shadowing
`SkillStore.Winners()` (`SkillStore.cs:1369-1379`) ranks `room` (`0`) above `agent` (`1`). Because promoted room copies stay live, they continue to shadow the `agent` copy in those rooms. Future edits to the `agent` copy do not take effect in those rooms unless the room copy is explicitly retired.

### 1.3 Cross-Agent Reuse Gap
Reusable playbooks (`delegated-artifact-qa`, `knowledge-base-from-web`, `weather-forecast-svg`) are currently trapped on a single `AgentId`. Moving or sharing a skill with another agent requires `Export .md/.zip` → switch agent → `Import`, creating disconnected clones that drift immediately.

---

## 2. Phase 1: UI Grouping & Safe Explicit Retirement (Non-Destructive `Share`)

Per Codex CLI review findings (#1, #2, #5), **keep `SkillStore.Share` non-destructive** and **do not run automatic startup cleanup** on `SharedVersion == Version`:
- Automatic retirement during `Share` would break `Undo` (`SkillActsTests.undoing_the_only_share_stops_sharing_and_only_a_share_starts_it_again`) when undoing the first `Shared` version tombstones the target and leaves zero live copies, and fails on equal-content shares where no target version is written.
- Automatic startup cleanup on `SharedVersion == Version` would silently delete valid overrides when the wider target was undone or updated by another room (`SkillPagesTests.cs:374`).

Instead:
1. **Group authorized rows by `name` in `SkillsPage.vue`:**
   - Render one card per unique skill `name` within the selected agent view (showing the highest-precedence wider copy: `agent` or assigned `org`, or the single `room` copy if no wider copy exists).
   - Keep every `skillId` addressable via a scope switcher inside the detail dialog, labeling room copies honestly by scope (`Private thread`, `In Group Chat`) without assuming an independent same-name room skill is a fork.
   - Show a compact badge (e.g., `+ 1 thread copy`) when additional authorized room/agent copies exist for that name.
2. **Snapshot-verified `MatchesWiderCopy` flag:**
   - In `SkillStore.ListForViewerAsync` and `ForViewerAsync`, compute `MatchesWiderCopy: bool` on each `room` skill by comparing **actual `CurrentVersion` snapshots** (`SameContent(roomCurrent, widerCurrent)`) against the live winning wider skill (`agent` if present, else assigned `org` if visible) — **never** relying on the stale `SharedVersion` marker.
3. **Explicit 1-click retirement in the detail dialog:**
   - When viewing a `room` copy alongside a wider copy, show an explicit **"Remove thread copy"** action (highlighting `"Identical to wider copy"` when `matchesWiderCopy === true`, and previewing which wider copy will take effect once removed) that calls `DELETE /api/skills/{id}` (`SkillAuthority.MayErase`).

---

## 3. Phase 2: Cross-Agent Shared Skills Library (`SkillReachKind.Org`)

Mirror Meshstead's **Knowledge Collections** pattern (`AgentDefinition.KnowledgeCollectionIds` in `src/Meshstead.Core/Agents/AgentDefinition.cs:75`), adapted to `Skill` and `SkillReach` with strict authorization, visibility, and concurrency guarantees.

### 3.1 Data Model & Marten Index
In `src/Meshstead.Core/Skills/SkillReach.cs`:
- Extend `SkillReachKind`: `public enum SkillReachKind { Room, Agent, Org }`.
- Add `SkillReach.Org => new(SkillReachKind.Org, Guid.Empty)` (`ToString() => "org"`, `TryParse("org", ...)`).

In `src/Meshstead.Core/Skills/Skill.cs`:
- **`Skill.Agent` sentinel:** When `Reach == "org"`, `Skill.Agent` is strictly `""` (non-null empty string, enforced at the write boundary).
  - The existing Marten unique index in `src/Meshstead.Web/Program.cs:473`:
    ```csharp
    .UniqueIndex(UniqueIndexType.Computed, SkillStore.LiveKeyIndex, s => s.OrgId, s => s.Agent, s => s.LiveKey)
    ```
    enforces unique live names across the shared library (`(OrgId, "", "org|<name>")`) with zero breaking DDL changes.
- **New properties on `Skill`** (meaningful when `Reach == "org"`):
  ```csharp
  /// <summary>When <see cref="Reach"/> is <c>org</c>, whether every agent in the org may use this skill.</summary>
  public bool AllAgents { get; set; }
  /// <summary>When <see cref="Reach"/> is <c>org</c> and <see cref="AllAgents"/> is false, the agent ids assigned this skill.</summary>
  public List<string> SharedAgents { get; set; } = [];
  /// <summary>Monotonic revision incremented on every assignment change via sharing updates.</summary>
  public int SharingRevision { get; set; }
  ```
- **`SkillVersion.Agent` / `SkillVersion.Reach`:** Store `""` and `"org"` respectively.
- **Quota (`SkillLimits.MaxSkills = 200`):** `org` skills count against the `org` reach (`OrgId == orgId && Agent == "" && Reach == "org" && DeletedAt == null`).

### 3.2 Resolution Precedence & Fail-Closed Visibility
- **Runtime resolution (`SkillStore.UsableAsync` & `Winners`):**
  - Query `(s.Agent == agent || s.Agent == "")` for `s.OrgId == orgId && s.DeletedAt == null`.
  - `SkillReach.Basics` allows `skill.Agent == use.Agent.Value` OR (`skill.Reach == "org" && skill.Agent == ""`).
  - `SkillReach.Usable` for `Org` requires `skill.Agent == "" && (skill.AllAgents || skill.SharedAgents.Contains(use.Agent.Value, StringComparer.Ordinal))`.
  - **Precedence (`Rank`):** `0: room:<use.Room>`, `1: agent`, `2: org`, `3: bundled`.
- **Consistent Read Visibility (`SkillReach.Visible`, Codex Finding #3):**
  - Load the org's `AgentDefinition` list in `SkillStore` read helpers and pass it to `SkillReach.Visible` / `CanSeeOrgSkill` consistently across `List`, `Get`, `GetVersion`, `Export`, and mutations (returning `404` for hidden `org` skills, preserving `SkillLeakTests` non-disclosure):
    - `caller.Role == OrgRole.Admin`: can see all live `org` skills in `caller.OrgId`.
    - Non-admin org member: can see an `org` skill **only if** `skill.AllAgents == true` **OR** `caller` has group access (`GroupAccess.CanAccessAgent(agentDef, callerPersonId, org)`) to **at least one** live agent in `skill.SharedAgents`.
  - **Strict revocation:** When an agent is unassigned from an `org` skill, future turns (`/skill`, `skill_view`, and `SkillReviewer`) stop seeing it immediately; non-admin users who only had access via that agent also lose read visibility (`404`).

### 3.3 Promotion Path, Pre-Read Auth & Destination Confirmation
Per Codex Findings #4 and #5:
- **Allowed promotion paths:**
  - `room → agent`: existing behavior (`SkillAuthority.MayShare`).
  - `agent → org`: **Admin-only** (`SkillAuthority.MayShareToOrg`: `caller.OrgId == skill.OrgId && skill.Reach == "agent" && caller.Role == OrgRole.Admin`).
  - **No direct `room → org` promotion:** Eliminates private-room leakage risk and eliminates the fallback-to-older-agent-v1 anomaly. Admins promote `room → agent` first, then `agent → org` if appropriate.
  - **Non-destructive:** `agent → org` keeps the source `agent` skill intact (user can explicitly remove it if no longer needed as an override).
- **Authorize exact transition BEFORE reading content (`ShareSkillEndpoint.LoadAsync`):**
  - Parse `ShareSkill` request (`Target`, `ExpectedTargetVersion`, `AllAgents`, `SharedAgents`) first.
  - Run `SkillAuthority.MayShare` (for `Target == "agent"`) or `SkillAuthority.MayShareToOrg` (for `Target == "org"`) **before** loading `SkillVersion` body or destination holder.
- **Explicit destination owner & destination confirmation:**
  - Update `LiveHolderAsync` and `LiveCountInAsync` to accept explicit `(Guid orgId, string ownerAgent, string reach, ...)` instead of deriving owner from `source.Agent`.
  - For `Target == "org"`, bind replacement to `ExpectedTargetVersion`:
    - If an `org` skill of that name does not exist yet, `ExpectedTargetVersion` must be `null` (else `409 Conflict`).
    - If an `org` skill of that name already exists, `ExpectedTargetVersion` must match `holder.Version` (else `409 Conflict` with `SkillCopy.ChangedSinceShown`), preventing silent overwrites of concurrent updates.
  - Update `AllAgents` / `SharedAgents` when creating a new `org` skill (or when explicitly requested on replacement, incrementing `SharingRevision`).

### 3.4 Admin-Only `Org` Authority, `ReadyAsync`, and `DigestForViewerAsync`
Per Codex Finding #6:
- **Admin-only `Org` mutations & undo:** For `SkillReachKind.Org`, `MayEdit`, `MayErase`, `MayShareToOrg`, `MayManageSharing`, and **`MayUndo`** all require `caller.Role == OrgRole.Admin` (no demoted-author exception).
- **`ReadyAsync`:** Keep separate dictionaries for `agent` holders vs `org` holders so having both an `agent` and `org` skill of the same name never throws a duplicate-key error. `Ready` on an agent's page evaluates room skills ready for `room → agent` promotion.
- **`DigestForViewerAsync`:** Keep per-agent digests scoped to that agent's `room` + `agent` skills so a single `org` edit does not multiply across every agent's unread feed.

### 3.5 API Surface (All via `SkillStore` — Honor `ReadPathTests`)
- **Extend `SkillRow` (`src/Meshstead.Web/Skills/SkillViews.cs`):**
  - `Reach`: `"room" | "agent" | "org"`
  - `AllAgents`: `bool`
  - `SharedAgents`: `IReadOnlyList<string>`
  - `SharingRevision`: `int`
  - `MatchesWiderCopy`: `bool`
  - `CanShareOrg`: `bool`
  - `CanManageSharing`: `bool`
- **Endpoints:**
  - `GET /api/agents/{agentId}/skills`: returns the agent's `room` + `agent` skills + assigned `org` skills visible to `caller`.
  - `GET /api/skills/shared`: returns live `org` skills visible to `caller` (plus `bundled` skills).
  - `POST /api/skills/{skillId}/share`: extended with `string? Target = null` (`"agent"` default, or `"org"`), `int? ExpectedTargetVersion = null`, `bool? AllAgents = null`, `IReadOnlyList<string>? SharedAgents = null`.
  - `PUT /api/skills/{skillId}/sharing`: Admin-only on `org` skills; body `{ sharingRevision, allAgents, sharedAgents }`; validates agent IDs belong to `caller.OrgId`; returns `409` on `SharingRevision` mismatch.
  - `POST /api/skills/shared/import`: Admin-only multipart/JSON import directly into `org` scope with `allAgents` / `sharedAgents`.

---

## 4. Frontend UX (`web/src/features/settings/pages/SkillsPage.vue` & `skillsApi.ts`)

1. **Single-Card Grouping by `name`:**
   - Group authorized rows by `name`: primary card shows the effective wider copy (`agent` or assigned `org`, or `room` if standalone).
   - Compact badge when additional copies exist (`+ 1 thread copy`).
   - Detail dialog includes a copy/scope switcher to inspect any copy, **"Remove thread copy"** (with preview of the wider fallback and `"Identical to wider copy"` note when `matchesWiderCopy` is true), or promote.
2. **Scope Selector (`Shared across agents` + Agents):**
   - Add **`Shared across agents`** (`value="__shared__"`) at the top of the `Agent` selector.
   - Per-agent views include assigned `org` skills badged `Shared · All agents` or `Shared · N agents`.
3. **Publish to Shared (`agent → org`) & Manage Agents (`PUT /api/skills/{id}/sharing`):**
   - Preview explicitly states who can read the skill (admins + members with access to assigned agents, or all org members if `All agents`), which agents will receive it, and whether it replaces an existing shared skill (`expectedTargetVersion`).
   - Admin can edit `All agents` / agent checkboxes via **Manage agents** using `sharingRevision` concurrency.
4. **Import Dialog:**
   - Supports importing directly into `Shared across agents` (with `All agents` / agent checkboxes) when `Shared across agents` is selected, or `All [Agent] threads` / `One room` for a specific agent.

---

## 5. Verification & Test Plan

- **`Meshstead.Core.Tests`:** `SkillReachTests` (`Org` parsing, `Usable`, `Visible` with `GroupAccess`), `SkillPromptTests` (precedence `Room > Agent > Org > Bundled`).
- **`Meshstead.Web.Tests`:**
  - `SkillActsTests`: `agent → org` share, `ExpectedTargetVersion` 409 conflict, `PUT /api/skills/{id}/sharing` + `SharingRevision` 409 conflict, non-destructive `room → agent` share + explicit delete, admin-only `org` undo.
  - `SkillLeakTests`: non-admin blocked from `org` share/edit/delete/import/sharing; non-admin without access to assigned agents gets `404` on `GET`, `GetVersion`, `Export`, and list; assignment revocation stops `/skill`, `skill_view`, and `SkillReviewer`.
  - `SkillPagesTests` / `SkillPackTests` / `SkillStoreTests` / `ReadPathTests`: `MatchesWiderCopy` snapshot accuracy (including stale `SharedVersion` case), `org` import, and `ReadPathTests` architecture gate.
- **Frontend (`web/`):** `SkillsPage.spec.ts` + `pnpm -C web typecheck`, `test`, `build`.
