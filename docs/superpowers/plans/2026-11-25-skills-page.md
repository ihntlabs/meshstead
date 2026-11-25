# Skills Page Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A person can see what each agent has learned, read a skill and its history, undo a change, share a skill and delete one.

**Architecture:** One page, Settings → Skills, over the endpoints that already exist under `src/Meshstead.Web/Skills`. No server change. The server decides who sees and may do what (`canShare`, `canDelete`, `canUndo`); the page only shows it.

**Tech Stack:** Vue 3, TanStack Query, the page pattern of `JobsPage.vue` and `MemoriesPage.vue`.

**Spec:** `docs/superpowers/specs/2026-11-12-skills-design.md`; plan `2026-11-12-skills.md` Tasks 14 to 16, reduced to one page. Left out: import, version diffs, the unread badge, the in-chat notice, mark-as-seen.

## Global Constraints

- Nothing a skill holds is rendered as HTML: names, descriptions and bodies are text (a body in a `<pre>`).
- A refusal shows the server's own title.
- Tests: what a person would write.

## Codex review (2026-11-25, verdict: revise) - all taken

Share previews everything it copies (the version read in full, files included, the room note not) and sends that version's number. Undo shows only for a change that is not undone, is not a delete and has a version before it, or is version 1. One mutation at a time; every act reads the list and the open skill again, a 403 or 404 closes the dialog, a 409 shows its title. Copy that does not overpromise. The JSON: `{skills, hiddenCount, bundled}`; detail `row`, `body`, `note`, `files {path, bytes}`, `history`; `reach` `room` or `agent`; enums as their names.

## Review Focus

1. A skill whose body holds markup shows as text. (Task 1)
2. An action the server says the reader may not do has no button. (Task 1)

---

### Task 1: the page

**Files:** Create `web/src/features/settings/skillsApi.ts`, `web/src/features/settings/pages/SkillsPage.vue`, `web/tests/SkillsPage.spec.ts`. Modify `web/src/app/router.ts` (`/settings/skills`), `web/src/app/settingsNav.ts` (`Skills`), `web/src/shared/query/keys.ts`, `web/tests/settingsNav.spec.ts`.

**Interfaces:** `listSkills(agentId)` `GET /api/agents/{agentId}/skills`; `getSkill(id)` `GET /api/skills/{id}`; `undoSkillChange(changeId)` `POST /api/skill-changes/{id}/undo`; `shareSkill(id, version)` `POST /api/skills/{id}/share` `{version}`; `deleteSkill(id)` `DELETE /api/skills/{id}`. Types as `SkillViews.cs` names them.

- An agent picker (the agents the caller sees), then that agent's skills: name, description, where it is used (`Your private chat` / `In {room}` / `Shared with this agent's chats`), when it last changed. `hiddenCount > 0` says `{n} more room skills you can't see.`
- A skill opens in a dialog: its body and note, files by name and size, its history (what, who, when) with Undo where `canUndo`. Share where `canShare`, after a confirm that shows the version's name, description, body and files in full (`GET /api/skills/{id}/versions/{number}`) and says every chat of this agent will use it; Delete where `canDelete`, after a confirm.
- [ ] Tests, failing first: the list shows an agent's skills; a body with `<script>` shows as text; no Share or Delete button without the right; Share shows the files before it sends the version; Delete asks first; a 409's title is shown.
- [ ] Implement. Vitest and `vue-tsc`. Commit. PR.
