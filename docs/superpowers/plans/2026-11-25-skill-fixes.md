# Skill Fixes Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** On the Skills page a person sees the words the specifics check found, can edit a skill, and "test a restore" no longer counts as the name of "Test Tester".

**Owner (Jeff, 2026-11-25):** wants to see what matched and to edit skills; `workspace-backup` flagged for "a person's name" is a false positive.

**Architecture:** The check stays in `SkillSpecifics`; what matched is worked out from the content a reader is already shown, when they read it, and never stored. Editing is one more act beside Share, Undo and Delete: the same gate, a pure decision in `SkillStore`, the same `SkillChange` written in the endpoint's one commit.

**Tech Stack:** Marten, Wolverine HTTP, Vue 3 with TanStack Query.

**Spec:** `docs/superpowers/plans/2026-11-12-skills.md`, `docs/superpowers/plans/2026-11-25-skills-page.md`.

## Facts (live, 2026-11-25)

People: `Jeff`, `Claude`, `Test Tester`. False hits are all lower case: `test a restore`, `Restore test before`, `write test in`. True hits are `Jeff`.

## Global Constraints

- **Names.** A display name counts whole, in any case (as today), and so does a one-word name. One word of a longer name counts only with its first letter a capital (`Will`, `WILL`; not `will`). A word that starts a sentence (`Test the restore`) still counts: the page shows it and a person decides. No word list.
- The check only advises ("looks safe to share", "stays in its conversation"): it blocks nothing, and Share still shows every word. That is why fewer hits are acceptable here.
- **What matched** is shown only to someone shown the content, from what they are shown (a note they may not read gives none), and is never stored, logged or put in a prompt. `SpecificFinding` and `FindingKinds` do not change.
- **Edit** (`PUT /api/skills/{id}`): who may Delete it may edit it (a room's skill: anyone in the room; the agent's own: an admin). The version they were shown must still be the skill's, else 409 and nothing is written. It writes a `Patched` version by the person: undoable, and it clears `ReviewedAt`, as every change does. The name, tags, `FromOutside`, reach and files' paths do not change; files are neither added nor removed.
- An edit counts as a person's correction: a reviewer's later change over it says "replacing a person's correction", as it does over one the reviewer cited. Share over the agent's own, and Undo, stay as they are.
- Person's sentences, not the tools' (those say "Send the call again").
- Tests: what a person would write; mutation checks only for who may edit and the note.

## Review Focus

1. Someone who may not read a note seeing its words among the matches. (Task 1)
2. An edit over a version the person did not see, or by someone who may only read the skill. (Task 2)
3. The reviewer changing a person's edit without saying so. (Task 2)
4. The page refetching while someone types. (Task 3)

---

### Task 1: the name rule, and what matched

**Files:** `src/Meshstead.Core/Skills/{SkillSpecifics,SkillStore,SkillReads}.cs`, `src/Meshstead.Web/Skills/SkillViews.cs`; `tests/Meshstead.Core.Tests/Skills/SkillSpecificsTests.cs`, `tests/Meshstead.Web.Tests/Api/SkillPagesTests.cs`.

**Interfaces (produces):**
- `public sealed record SpecificMatch(SpecificKind Kind, string Place, string? Text)`; `Text` null when a pattern ran out of time. At most `MaxMatches = 20` in all, each kind, place and text once, a text cut to 80 characters.
- `SkillSpecifics.Matches(string description, string body, string note, IReadOnlyList<SkillFile> files, IReadOnlyCollection<string> peopleNames, string name)`: the same table and places as `Check`.
- `ShownSkill.Matches`; `SkillPage.Found: IReadOnlyList<SkillFound>`, `SkillFound(string Kind, string Place, string? Text)`, `Kind` in words (`a person's name`).
- The digest checks again, from their current versions in one load, the reviewed skills stored with `PersonName`, and drops that kind where the rule no longer finds it (a correction of old flags; a skill whose version is gone keeps its own). One left with no kind may be ready, by Ready's own gates. `SkillDigest.Stays` becomes `IReadOnlyList<StayingSkill>`, `StayingSkill(Skill Skill, IReadOnlyList<SpecificKind> Kinds)`.

- [ ] Failing tests. Core: `one_word_of_a_longer_name_counts_only_with_a_capital` (`Test Tester`: `test a restore`, `write test in` not found; `ask Test`, `TESTER said` found); `matches_say_what_and_where` (an email in the body, a name in a file). Web: `the_page_says_what_was_found` (kind, place and text); `a_note_someone_may_not_read_gives_no_matches`; `a_skill_the_rule_now_clears_no_longer_stays` (stored flagged with clean content: ready, not stays); the test that sets `FindingKinds` by hand gets content that holds one.
- [ ] Implement; Core suite and `*Skill*` Web tests. Commit.

### Task 2: edit

**Files:** create `src/Meshstead.Web/Skills/EditSkill.cs`; modify `src/Meshstead.Core/Skills/{SkillActs,SkillAuthority,SkillStore,SkillCopy}.cs`, `src/Meshstead.Web/Skills/{SkillViews,SkillActAnswers}.cs`; `tests/Meshstead.Web.Tests/Api/SkillActsTests.cs`, `tests/Meshstead.Core.Tests/Skills/SkillAuthorityTests.cs`.

**Interfaces (produces):**
- `SkillAct.Edit`; `SkillAuthority.MayEdit(Skill, Room?, Person)`: the rule of `MayErase`. A removed skill is not found (`Visible`, as Share).
- `SkillEdit(string? Description, string? Body, string? Note, IReadOnlyList<SkillFile>? Files)`: null leaves a thing as it is. `Files` are the files it changes, by a path the skill has; any other path is refused.
- `SkillStore.EditReadsAsync(IQuerySession, SkillActTarget, CancellationToken)`: current version and the org's display names (`SkillActReads.People`, empty for other acts).
- `SkillStore.Edit(SkillActTarget, SkillActReads, SkillEdit, int shownVersion, Person, DateTimeOffset)` answering `(SkillActAnswer, SkillChange?)`: 409 `ChangedSinceOpened`; a new `SkillActResult.Invalid` (400, its sentence) for a description, empty body, size or path that breaks a rule, and for a note on the agent's own. Nothing changed: no version, the head stored as it is. Otherwise the check runs and a `Patched` version by the person is written (`Built`, `Stamp`, `Oldest`).
- `PUT /api/skills/{skillId}`, body `EditSkill(int Version, string? Description, string? Body, string? Note, IReadOnlyList<SkillFile>? Files)`, 204. `SkillRow.CanEdit`.
- Copy: `ChangedSinceOpened` = "This skill changed since you opened it. Look again before saving."; `EditDescription` = "A description is one line of up to 200 characters."; `EditBody` = "The steps can't be empty, and can be at most 100 KB."; `EditNote` = "A note can be at most 8 KB."; `EditFiles` = "A skill's files can be at most 2 MB in all, and only the files it has can be changed."

- [ ] Failing tests: `an_edit_is_the_persons_version_and_can_be_undone` (clears a finding and the flag on the head); `an_edit_over_a_newer_version_is_refused`; `someone_outside_the_room_cannot_edit_and_a_member_cannot_edit_the_agents_own` (404, 403); `a_review_over_an_edit_says_it_replaced_a_correction`; `an_edit_leaves_what_it_does_not_say` (files, note, tags, from-outside); `an_edit_that_breaks_a_rule_is_refused` (an empty body, an unknown file path); `MayEdit` beside `MayErase` in the authority tests.
- [ ] Implement; Core and full Web suites. Commit.

### Task 3: the page

**Files:** `web/src/features/settings/{skillsApi.ts,pages/SkillsPage.vue}`, `web/tests/SkillsPage.spec.ts`, `README.md`, `docs/handoff/roadmap.md`.

**Interfaces (consumes):** `SkillPage.found`, `SkillRow.canEdit`, `PUT /api/skills/{id}`.

- [ ] Failing tests: the open skill lists `A person's name: “Jeff”, in the body`; a `stays` line opens its skill; Edit shows the description, steps, note (a room's) and each file's text, sends only what changed with the version opened, and a refusal stays on screen with what was typed; a refetch while editing does not change what was typed.
- [ ] Implement: an `edit` step in the dialog beside `share`; the text comes from `getSkillVersion` (its type gains `note`), copied once with the skill's id and version when the step opens; a late answer for another skill is dropped, and losing access closes it. README "Skills" says people see what was found and may edit; roadmap. Core, Web, Vue suites. Commit.

## Codex review (2026-11-25, verdict: revise)

Taken: no renaming in Edit; an edit counts as a correction; the digest checks again name flags only; the editor holds one version. Not taken: keeping file text out of the matches (the version endpoint gives it to the same readers, `SkillReach.Visible`). Accepted as it says: a capital at the start of a sentence is found, a lower-case part of a longer name is not.

Deploy: core only. No stored shape changes.
