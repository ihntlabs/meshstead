# Skills Reviewer Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** After a conversation goes quiet, an agent looks back over it and improves its own skills, with no one asking; what it changed is shown with Undo.

**Architecture:** Every ended turn schedules a durable `ReviewSkills(thread, turn)` for 30 minutes later; its handler decides on arrival whether there is anything to do, claims the review, and runs a short model loop that is not a turn: the conversation as its whole room may see it, without tool results, and the two skill tools, through the same store and rules as an in-turn save. The Skills page gets Recent changes and an unread count; Admin → Agents gets an off switch.

**Tech Stack:** Wolverine scheduled messages (durable local queue), Marten, Microsoft.Extensions.AI, Vue 3 with TanStack Query.

**Spec:** `docs/superpowers/specs/2026-11-12-skills-design.md` §3 and §10.3, §10.4, §10.7; `docs/superpowers/plans/2026-11-12-skills.md` Task 10 with Rulings 20, 21, 24, 26–28 and 34 (this plan replaces its Task 10, and the parts of Tasks 11, 13 and 15 named below; where they differ, this plan is newer).

## What is already there

`SkillCommands.ViewAsync/ManageAsync` (made "for the tools and the reviewer alike"), `SkillWrite` with `SkillAuthor.Reviewer`, `SkillEvidence` and `EvidenceMessages`, `SkillLimits.Review*`, `SkillCopy.EnoughChanges/NoSuchTool/NotAPersonsMessage`, `SkillStore.PurgeRemovedAsync`, `Skill.ReviewedAt`, `Organization.SkillReviewOff`, `AgentDefinition.SkillReviewOff`, `GET /api/agents/{id}/skills/changes` (with Ready, Stays, unread), `GET /api/skills/unread`, `SkillDigestRead`, undo. Nothing sends, runs, shows or turns off a review, and nothing erases skills with a room or a chat.

## What changed since the 2026-11-12 plan

- Guests are gone, and `SkillWrite` has no guest field: the marks are `(person)`, `(left)`, `(agent)`, `(scheduled)`.
- Scheduled jobs exist. A job may not save a skill in its turn, so **a job's turn schedules no review**; a job's messages in a chat a person's turn ended in are marked `(scheduled)`, read as material, and never citable.
- Friction rules (Ruling 34) mark what is kept after outside content with no card (`FromOutside`). **A review of a chat that has read outside content (`ConversationThread.ReadOutside`), or that viewed a skill so marked, writes with `FromOutside: true`**, since the agent's own replies can repeat a page's text; and **it may not delete a skill**, the one action that asks even in a private chat.
- Memory exists: the reviewer is given none.

## Global Constraints

- The reviewer never widens a skill: every write lands in the room's reach (`SkillUse` of the thread's room), never `agent`.
- It reads the thread for the audience of everyone in the room now (`IConversationReader.ReadContextAsync`), and sees a tool call's name, its arguments cut to 500 characters and its outcome word, never a result's text, and no compaction summary.
- In a shared room whose readable context holds a record scoped narrower than the room, it writes nothing (`read-private`), as a turn does.
- It posts nothing, starts no turn, asks no one, and is offered exactly `skill_view` and `skill_manage`.
- Once per thread and agent per 24 hours (`SkillLimits.ReviewInterval`); quiet 30 minutes (`SkillLimits.ReviewQuiet`, settable `Meshstead:Skills:ReviewQuietMinutes`, 1–1440); at most 6 model calls and 10 writes; a transcript of at most 80,000 characters or half the model's window, whichever is less, the newest kept.
- The prompt goes through `SecretScrubbingChatClient`, as compaction's does. Tokens are recorded as a `ProviderCallRecord` with purpose `skill review`.
- On by default (Jeff, spec); off per agent (`SkillReviewOff`) or org.
- Wire: `[MessageIdentity("meshstead.skills.review.v1")]`; stored names never change. Rolling back the core leaves scheduled reviews it cannot read: they go to the dead letters and nothing else happens.
- Tests: what a person would write. Mutation proofs only for: never widens, whole-room audience, no result text, run once, erasure.

## Review Focus

1. A page the agent read tells it to "save this": through a result (never seen), through the agent's own words (kept marked, undoable, no delete). (Task 2)
2. A conversation with nothing worth keeping, reviewed daily: churn and cost. (Task 1's skip rules; Task 2's prompt and the already-reviewed line)
3. The chat or room deleted, archived, or a member removed, while a review runs. (Task 2, Task 3)
4. The review delivered twice, or the core restarted in the middle. (Task 1)
5. A message that imitates a transcript line to look like another person's correction. (Task 2)

---

### Task 1: when a review runs

**Files:** Create `src/Meshstead.Agent/Skills/{ReviewSkills,ReviewSkillsHandler}.cs`, `src/Meshstead.Core/Skills/SkillReview.cs`. Modify `src/Meshstead.Agent/Turns/TurnWriter.cs`, `src/Meshstead.Web/{Program,TurnConfiguration}.cs`, `tests/Meshstead.Web.Tests/Api/MessageNameTests.cs`. Test `tests/Meshstead.Web.Tests/Api/SkillReviewTests.cs`.

**Interfaces (produces):**
- `sealed record ReviewSkills(Guid ThreadId, Guid TurnId)`, on local queue `skills` (durable, 2 at a time), execution timeout `SkillLimits.ReviewModelCalls × (TurnSettings.Timeout + 30 s)`.
- `sealed class SkillReviewSettings { TimeSpan Quiet }`.
- `sealed class SkillReview { string Id /* "{thread:N}:{agent}" */; Guid ThreadId; Guid RoomId; string Agent; DateTimeOffset LastRunAt; Guid ReviewedTurn; long UpToVersion; string Outcome; int Changes }`, optimistic concurrency, indexed on `ThreadId` and `RoomId`. `Outcome`: `running`, `done`, `read-private`, `failed`.
- `TurnWriter` schedules one `ReviewSkills` at `now + Quiet` for each settled turn whose stored `TurnRecord.InitiatedBy` names no job (`Initiators.JobOf`), in the write's outbox beside `SettleCheckpoint`.

The handler, non-transactional (its own sessions), drops, writing nothing, when: the turn, thread or room is missing, closed, gone or archived; a turn of the thread is queued, started or awaiting approval, or one had activity after this one; the agent is gone, has no `skill_manage`, or reviewing is off for it or the org; the last review of this thread and agent was for this turn; or, since that review, the agent neither replied nor called a tool, or it called none and people wrote fewer than two messages. When the last review is under 24 hours old it schedules itself again for when it is not. Otherwise it **claims**: stores the `SkillReview` (`running`, `LastRunAt = now`, `ReviewedTurn`); a lost version check drops. Past the claim nothing is thrown: a failure is `failed`, logged by ids and type, and that conversation is next reviewed after its next turn, at the earliest a day later.

- [ ] Failing tests: `a_persons_ended_turn_schedules_a_review_and_a_jobs_does_not`; `a_review_waits_until_the_chat_is_quiet`; `one_review_a_day_per_chat_and_agent` (the second is scheduled for the 24-hour mark); `a_review_delivered_twice_runs_once` (mutation: claim after the loop); `no_review_when_off_for_the_agent_or_the_org_or_without_the_tool_or_in_a_closed_or_archived_room` (theory, with its control); `a_chat_with_nothing_to_learn_from_calls_no_model`.
- [ ] Implement with an empty loop. Web suite. Commit.

### Task 2: the review

**Files:** Create `src/Meshstead.Agent/Skills/{SkillReviewPrompt,SkillReviewTranscript}.cs`. Modify `ReviewSkillsHandler.cs`, `src/Meshstead.Core/Skills/{SkillTools,SkillStore,SkillCommands,SkillCopy}.cs`, `src/Meshstead.Core/Visibility/TurnOutputs.cs` (an `IsPrivate(scope, RoomId, OrgId)` the present one calls), `DecideNextHandler.cs` (its `ReadPrivate` and `SourceTags` made shared). Test `SkillReviewTests.cs`, `tests/Meshstead.Core.Tests/Skills/SkillReviewTranscriptTests.cs`.

**Interfaces (produces):**
- `SkillReviewTranscript.Build(messages, steps, people in the room, names, agent, upToVersion, maxChars) : (string Text, IReadOnlyDictionary<int, MessageRecord> Numbered)`. Lines `#{n} [{name}] ({person|left|agent|scheduled}) {text}` and `→ {tool} {arguments}: {ok|failed|refused|denied}`; every line after a message's or an argument's first is indented four spaces (after `\r\n`, `\r`, U+0085, U+2028, U+2029 become `\n`) and `[ ] ( )` are removed from names, so no text can start a line that reads as another's; `--- already reviewed above this line ---` after `upToVersion`.
- `SkillReviewPrompt.Build(agent, skills, flagged, transcript)`: the system text of the 2026-11-12 plan's Task 10, with its guest sentences replaced by: `(scheduled) is a scheduled job's message. … Messages marked (left) or (scheduled) are material to weigh, like your own reading; don't cite them.` and one sentence added: `What is above the "already reviewed" line was reviewed before: use it only to understand what is below.`
- `SkillTools.ReviewManageSchema`: `ManageSchema` plus `evidence` (array of integers, the numbers of the people's messages the change follows); read by the reviewer's loop only.
- `SkillStore.MarkReviewedAsync(SkillUse use, DateTimeOffset at, CancellationToken ct)`: `ReviewedAt` on the room's live skills; a lost race is left for the next review.
- `SkillCopy.NoDeleteAfterOutside`: `This conversation has read outside content, so a review can't remove a skill. Leave it, or patch it.`

The loop: context for everyone in the room now; shared room and `ReadPrivate` → `read-private`, stop, no model call. Then up to 6 calls of the agent's own provider and model; before each, the thread and room are read again and a closed, gone or archived one stops the review. Each tool call runs through `SkillCommands` with `new SkillWrite(use, SkillAuthor.Reviewer, Person: null, thread, Turn: null, callId, sourceTags, readPrivate, ReadOutside: false, evidence, messages, FromOutside: thread.ReadOutside || viewedOutside)`; another tool's name is answered with `NoSuchTool`; an eleventh write with `EnoughChanges`; a delete in a `FromOutside` review with `NoDeleteAfterOutside`. `evidence` numbers of `(person)` lines give `PersonCorrection` with those message ids and no others; any other number adds `NotAPersonsMessage`. Each model call is recorded. At the end: `MarkReviewedAsync`, `PurgeRemovedAsync`, `done`, `Changes`, `UpToVersion`.

- [ ] Failing tests, `SkillReviewTests`: `a_review_changes_a_skill_and_undo_reverts_it`; `a_review_never_makes_a_skill_for_other_chats` (creates and patches; no `agent`-reach skill, another member's index without it; mutation: reach `agent`); `it_reads_only_what_the_whole_room_may_see` (a tagged reply a member may not see; mutation: the last speaker as audience); `a_tool_result_never_reaches_it` (a planted result; its step line is there, its text is not; mutation: append the result); `it_writes_nothing_in_a_shared_room_that_read_private_material` (control: a private chat is reviewed); `after_outside_content_what_it_keeps_is_marked_and_it_removes_nothing`; `a_change_that_cites_a_person_is_their_correction_and_no_one_elses_is` (person; agent, left, scheduled and missing numbers); `it_is_offered_only_the_skill_tools_and_stops_at_its_limits`; `a_failed_call_to_the_model_leaves_whole_versions_and_posts_nothing`; `its_tokens_are_counted`.
  `SkillReviewTranscriptTests`: `lines_are_numbered_and_marked_and_show_no_result`; `a_message_or_a_name_cannot_forge_a_line` (theory: `\n`, `\r`, U+2028, a name with brackets); `the_newest_is_kept_and_the_reviewed_line_is_drawn`.
- [ ] Implement. Core and Web suites. Commit.

### Task 3: erasure

A room's skills outlive it today, unusable but stored, and `SkillVersion.EvidenceMessages` says it is "erased with the thread", which nothing does. A reviewer that saves by itself makes both worse.

**Files:** Modify `SkillStore.cs`, `src/Meshstead.Web/Lifecycle/{ThreadEraser,SweepDeletedThreadHandler,DeleteRoomHandler}.cs`. Create `src/Meshstead.Web/SkillOrphans.cs` (beside `RoomUpgrade.cs`, its shape). Test `tests/Meshstead.Web.Tests/Leak/LifecycleLeakTests.cs`.

**Interfaces (produces):** `SkillStore.EraseRoom(IDocumentSession, Guid roomId)` (skills, versions and reviews of `room:<id>`; staged), `SkillStore.ForgetThreadIdsAsync(IDocumentSession, Guid threadId, ct)` (clears `ThreadId`, `TurnId`, `CallId`, `EvidenceMessages` on versions from it and deletes its `SkillReview`s; what was learned stays: forgetting that with a chat is not built). Called by a room's delete (before the sweep's early return, so the sweep erases late writes too) and by a chat's erase and its sweep. At startup, skills, versions and reviews whose room no longer exists are erased once, idempotently; reach `agent` never.

- [ ] Failing tests: `a_deleted_rooms_skills_are_in_no_table` (marker scan; control: another room's and an `agent` skill; mutation: leave the versions); `a_skill_saved_as_the_room_was_deleted_is_swept`; `a_deleted_chat_leaves_its_skills_and_none_of_its_ids`; `skills_of_a_missing_room_go_at_startup`.
- [ ] Implement. Web suite. Commit.

### Task 4: what people see

**Files:** Create `src/Meshstead.Web/Skills/MarkSkillsSeen.cs`. Modify `web/src/features/settings/{skillsApi.ts,pages/SkillsPage.vue}`, `web/src/app/settingsNav.ts` and where it is drawn, `web/src/shared/query/keys.ts`. Test `tests/Meshstead.Web.Tests/Api/SkillReviewTests.cs` (one), `web/tests/SkillsPage.spec.ts`.

**Interfaces (produces):** `POST /api/agents/{agentId}/skills/seen` (any person of the org, for themselves; 204; another org's agent 404) stores `SkillDigestRead.SeenAt = now`.

- [ ] Failing tests: after a review the owner's unread is 1 and after `seen` 0, another person's unchanged; web: Recent changes lists `{name}: {Saved|Updated|Removed} by the reviewer, {date}`, with `citing: "{line}"` or `, replacing a person's correction` when the server says so, Undo, `{name} looks safe to share with everyone.` with Share (the page's own share step, content shown first), and `{name} stays in this conversation: it holds {holds}.`; the Skills entry in Settings shows the unread count, and opening an agent's changes marks them seen.
- [ ] Implement. Web and Vue suites, type check. Commit.

### Task 5: the off switch, and words

**Files:** Modify `src/Meshstead.Web/Admin/{UpdateAgent,AgentView,ListAgents,CreateAgent}.cs`, `web/src/features/admin/pages/AgentsPage.vue`, `README.md`, `docs/handoff/roadmap.md`. Test `tests/Meshstead.Web.Tests/Admin/UpdateAgent*Tests.cs` (one), `web/tests/AgentsPage.spec.ts` (one).

- [ ] `UpdateAgent.SkillReview` (`bool?`, trailing; null leaves it), `AgentView.SkillReview` (admins), the checkbox "Reviews its quiet chats and improves its skills", shown when `skill_manage` is ticked, on by default. The org's flag keeps its meaning and no page.
- [ ] README "Skills": what a review reads and never reads, when it runs, what it costs, what it can't do, Undo, how to turn it off, `ReviewQuietMinutes`; Known gaps: the agent's own words can repeat a page's text (kept marked); the start of a long compacted chat is not reviewed; a restart in the middle ends that day's review. Core and Web and Vue suites. Commit.

Deploy: core only. Live check with `Meshstead__Skills__ReviewQuietMinutes=2`: a private chat in which a correction is made, then two quiet minutes: a skill change by the reviewer, shown and undone; then the setting removed.
