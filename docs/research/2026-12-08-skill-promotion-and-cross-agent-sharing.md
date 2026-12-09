# Skill Grouping, Promotion, and Cross-Agent Library (Greenfield `Room → Library` Design)

## 1. Problem
1. **Duplicate cards on the Settings → Skills page:** When an agent learns or forks a skill in a private thread or group room and it is also promoted to wider use, `SkillsPage.vue` rendered a separate card for every `Skill` row sharing the same `name`.
2. **Legacy 3-reach complexity (`Room > Agent > Org`):** Requiring two promotion hops (`room → agent → org`) and maintaining separate `agent` and `org` reaches added unnecessary UI steps, duplicated API parameters, and created stale-shadow confusion on a greenfield codebase.

## 2. Unified Greenfield Model: `Room → Library → Bundled`
Skills now have exactly **two stored reaches**:
1. **`room:<guid>`** (`SkillReachKind.Room`) — owned by a single conversation (`Agent = <agentId>`).
2. **`library`** (`SkillReachKind.Library`) — org-wide shared library (`Agent = ""`), with explicit agent assignment:
   - `AllAgents: bool` — available to every agent in the org.
   - `SharedAgents: List<string>` — available to specific assigned agents when `AllAgents == false`.
   - `SharingRevision: int` — monotonic optimistic concurrency counter for assignment updates.
3. **Bundled skills** (`IBundledSkills`) — read-only built-ins evaluated after stored skills.

**Turn-time resolution precedence:**
- `Room (0) > Library (1) > Bundled (2)` — enforced in `SkillStore.Winners` and `SkillReach.Usable`.

## 3. Authority & Security Invariants
- **Promotion (`POST /api/skills/{skillId}/share`, `Room → Library`):**
  - Source gate: `SkillAuthority.MayShare` (private room: `PrivateTo == caller.Id`; shared room: `room.Owner == caller.Id || caller.Role == Admin`, caller must be in the room).
  - **Non-admins:** may only share for the source skill's own agent (`AllAgents = false`, `SharedAgents = [source.Agent]`). Attempting `allAgents = true`, naming other agents, or overwriting an existing multi-agent/`AllAgents` library skill returns `403 Forbidden` (checked in `LoadAsync` before reading versions where possible, and enforced in `SkillStore.Share`).
  - **Admins:** may assign `AllAgents` or any valid org `SharedAgents` in one step during `Share`.
  - **Concurrency & Non-disclosure:** If a library skill of the same `name` exists, `SkillReach.Visible` is checked first (`409 SkillCopy.SharedNameHidden` when hidden), and `expectedTargetVersion` prevents blind overwrites (`409 SkillCopy.ChangedSinceShown`). `Share` is non-destructive (the source room skill remains intact with `SharedVersion` updated; users can explicitly remove identical thread copies in the UI).
- **Library Mutations (`Edit`, `Erase`, `Undo`, `ManageSharing`, `Import`):**
  - Strictly **Admin-only** (`SkillAuthority`). No demoted-author undo exception on `library` skills.
  - `PUT /api/skills/{skillId}/sharing` checks `SharingRevision` (`409` on conflict) and validates all `SharedAgents` belong to the caller's org (`400` on invalid agent).
- **Read Visibility (`SkillReach.Visible` / `VisibleIfLive`):**
  - A `library` skill is visible to `Admin`, when `AllAgents == true`, or when `GroupAccess.CanAccessAgent(a, viewer, org)` is true for at least one live org agent in `SharedAgents`. Hidden skills return the exact same `404` as missing skills.
  - `MatchesWiderCopy` compares actual `CurrentVersion` snapshots (`SameContent`), never trusting `SharedVersion` alone.
- **Read-Path & Endpoint Gates:**
  - All `Skill` and `SkillVersion` reads go strictly through `SkillStore` (`ReadPathTests`).
  - All HTTP endpoints are classified in `EndpointAuthorizationTests.Audiences`.

## 4. Startup Data Migration (`SkillUpgrade`)
- `SkillUpgradeStartup` runs `SkillStore.MigrateLegacyReachesAsync` once at startup (idempotent on subsequent runs):
  - Converts deleted legacy `agent` / `org` skills to `Reach = "library"`, `Agent = ""`, `LiveKey = "library|{Name}|{Id:N}"`.
  - Converts live legacy `org` skills to `Reach = "library"`.
  - Converts live legacy `agent` skills to `Reach = "library"`, `Agent = ""`, `AllAgents = false`, `SharedAgents = [oldAgent]`.
  - On cross-agent name collisions: merges `SharedAgents` if `CurrentVersion` content is identical (deleting the duplicate), or legally disambiguates the colliding skill's name (`DisambiguateName`) if content differs.

## 5. UI & API Surface
- `SkillsPage.vue` groups multiple rows with the same `name` into one card (showing `Library` primary + `+ N thread copy/copies` badge), with a `"Shared library"` scope selector and per-agent views.
- `SkillDetailDialog.vue` provides a scope switcher across copies, an identical-copy `"Remove thread copy"` banner, one-step `Share` (with admin agent picker + `expectedTargetVersion`), and `Manage agents`.
- `SkillImportDialog.vue` offers two scopes: `Shared library (admin only)` and `A specific conversation`.
