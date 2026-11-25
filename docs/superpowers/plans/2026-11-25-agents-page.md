# Agents Page Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** On Admin → Agents a person sees that a change is not saved until they save it, and the tools take seven lines instead of twenty-two boxes.

**Found (Jeff, 2026-11-25):** he ticked the memory tools and they "don't save": the button is far below the list, under the persona and the prompt panel, and a refusal shows at the top of the page. And the list "just makes the scroll get longer and longer".

**Architecture:** One page (`AgentsPage.vue`), a new `ToolGroups.vue`, and one new word per tool on the server (`ToolDefinition.Group`), so a plugin's tools land in the right group without touching the page.

**Tech Stack:** Vue 3, vue-router, TanStack Query, Vitest; Wolverine HTTP.

**Spec:** this file (owner's yes, 2026-11-25: groups, save bar, leave warning; not an inner scrolling pane).

## Global Constraints

- Nothing about what is saved changes: one PUT with the same body, and `containers` and `skillReview` only when changed.
- Not shown, because ticking them does not change what the agent may call: the always-offered tools (`IToolCatalog.AlwaysOffered`, `artifact_read`) and `job_check` (`JobTools.OfferedTo`). The server still lists them, marked `Automatic`; an agent that has them stored keeps them.
- A tool the agent holds that is not installed makes the server refuse every save (400, today too). It is shown as `No longer installed: {name}` with Remove.
- The page works by keyboard and with a screen reader: a group is a button with `aria-expanded`; its boxes stay in the page while closed.
- Tests: what a person would write.

## Codex review (2026-11-25, verdict: revise)

Taken: "does not change what it may call" rather than "changes nothing"; hidden tools told from uninstalled ones, which get a Remove; suggestions from a persona only turn on what is shown; while a save is on its way the fields stay editable and switching, Discard and the id are locked; one baseline for what is unsaved and for the two flags; placement, names and focus said; fewer tests. Not taken: the groups as a map in `AdminTools` (each tool says its own, so a plugin's lands right: told to the owner).

## Review Focus

1. A save refused or failed: the change is still there, still marked unsaved, and the reason is next to the button. (Task 2)
2. Typing while a save is on its way: what was typed after stays unsaved. (Task 2)
3. Switching agents, "New agent", leaving the page or closing the tab with unsaved changes: asked first, and "Keep editing" keeps everything. (Task 2)
4. A refetch of the agents (another tab saved) never resets or marks the form. (Task 2)
5. A tool with a group the page does not know. (Task 1)

---

### Task 1: groups

**Files:** Modify `src/Meshstead.Abstractions/Tools/ToolContracts.cs`, the tools' definitions in `src/Meshstead.Tools`, `src/Meshstead.Web/Admin/AdminTools.cs`, `web/src/features/admin/{api.ts,pages/AgentsPage.vue}`. Create `web/src/features/admin/components/ToolGroups.vue`. Test `tests/Meshstead.Web.Tests/Api/AdminToolsTests.cs`, `web/tests/AgentsPage.spec.ts`; the rows in `AdminAnswerTests`.

**Interfaces (produces):**
- `ToolDefinition(…, string Group = ToolGroups.Other)`, trailing; `static class ToolGroups { Workspace, Web, Memory, Skills, Jobs, Lists, Basics, Other }` (constant names as shown).
  Workspace: `terminal`, `execute_code`, `read_file`, `write_file`, `list_files`, `share_file`. Web: `web_search`, `web_fetch`. Memory, Skills, Jobs, Lists: theirs. Basics: `current_time`.
- `ToolListing(Name, Description, Effect, Note, Group, Automatic)`; `Automatic` for `catalog.AlwaysOffered` and `JobTools.Check`.
- `ToolGroups.vue`: props `tools`, `modelValue: string[]`; emits `update:modelValue`. Groups in the order above, unknown ones after them by name, `Other` last. Each: a button `{group}` with `{n} of {m} on` and `aria-expanded`, closed at first; "Turn on"/"Turn off" for the group ("Turn off" when all its tools are on); its tools as today (name, "asks first", description, note).

- [ ] Failing tests. Server: the two are `Automatic` and no other is, and every tool of the product has a group other than `Other`. Web: groups in order with counts; a group opens; its switch turns on and off exactly its tools; an unknown group is shown; an automatic tool is not, and is kept by a save; an uninstalled one is removed by its button.
- [ ] Implement. "Turn on all" and "Turn off all" stay above. Web (server) and Vue suites. Commit.

### Task 2: the save bar and the question

**Files:** Modify `AgentsPage.vue`, `web/tests/AgentsPage.spec.ts`.

**Interfaces:** `baseline` (the form as loaded or last saved; also what `containers` and `skillReview` are compared with), `dirty` (the form, its tools sorted, is not it). Only `edit`, `startNew`, a successful save and Discard set it.
- The bar: sticky at the bottom, outside the card, shown when `dirty`, saving, or the last save of this agent failed, and always for a new agent: `Unsaved changes` (for a new agent `Not created yet`), the failure's sentence (`data-save-error`, `role="alert"`; the page's top line keeps only what could not be loaded), Discard (an existing agent's, back to `baseline`, off while saving) and Save changes / Create agent (`form="agent-form"`, disabled as today).
- The bar is the last thing in `AdminPage`'s scroll column, `sticky bottom-0` with the safe area's padding; the page's column gives it room. A save in flight disables it, the agent buttons and the new agent's id, and a second submit is ignored. A successful save sets `baseline` to what was sent; what was typed since stays unsaved. A failure's sentence goes on the next save, Discard or switch.
- Switching agents or "New agent" while `dirty` opens a dialog: `Leave without saving?` · `Your changes to {name} are not saved.` · Keep editing · Discard changes. Leaving the route asks the same (`onBeforeRouteLeave`); closing the tab uses `beforeunload`.

- [ ] Failing tests: nothing changed shows no bar; a tick shows it and Discard removes it; a refused save keeps the bar with the server's sentence beside the button and the change; typing during a save stays unsaved; a switch while dirty asks, Keep editing keeps the form and the agent, Discard changes switches; leaving the route asks (with a router); a background refetch neither resets nor marks the form.
- [ ] Implement; the old button at the bottom of the form goes. Vue suite, type check. Commit.

Not here: Settings → Skills (later, when there are enough skills to need a search), the model check on save.

Deploy: core only.
