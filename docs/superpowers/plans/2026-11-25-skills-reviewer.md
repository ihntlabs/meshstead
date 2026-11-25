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
- Friction rules (Ruling 34) let a save after outside content go without a card only in the person's own private chat, marked `FromOutside`, and a delete always asks. A review asks no one, and the agent's own words can repeat a page's text, so once a chat has read outside content (`ConversationThread.ReadOutsideAt`; a chat from before the mark was kept counts as read from its start):
  - **in a private chat** the review goes on, writes with `FromOutside: true`, and may not delete a skill;
  - **in a shared room** the agent's and other agents' messages and calls after that moment are left out of the transcript. The review still learns from what people wrote, and from everything before. Nothing a page said reaches it, so nothing there is marked.
  - A skill marked `FromOutside`: a private review that views it marks what it writes after; a shared room's review has it neither in its index nor by `skill_view` (not found).
- Memory exists: the reviewer is given none.
- Job runs stay out for now (Jeff, 2026-11-25: "we can revisit. it's less important"). The reason jobs save no skills was partly the approval card, which a review never shows; adding them later means private chat only, marked, no deletes.

## Codex review (2026-11-25, verdict: revise)

Third pass: a turn left `Queued` for good no longer holds reviews up. Not taken: a due row in place of the messages (each turn's message is delivered once and only the latest turn's is put off, so what waits is bounded by the turns of the last half hour; a duplicate is stopped by the claim); a turn's end in the quiet clock (a silent turn ending moments before costs nothing: no one wrote).

Second pass: taken but for those three. Found while revising: a review put off a day must not pile up beside every other turn's, so only the agent's latest turn keeps one.

Taken: withheld calls left out whole, and only catalogue tool names shown; a step's `ReadPrivate` and tags counted, and the tags of every skill viewed carried on; outgoing call arguments scrubbed as a turn's are; the system text static, with names, descriptions and everything else as data in the user message; `evidence` parsed on its own; outside-tainted shared chats (above); the audience, room, thread, agent and switches re-read before each model call and each write; what insert and update mean for the claim, and a claim left `running` by a crash; stable usage ids; a change only to the version it viewed; quiet counted from messages and turn ends, not from the lease time; what counts as something to learn; `ReviewedAt` only on what it read or wrote; a bound on the whole prompt; no version for a write that changes nothing; "seen" through what the page loaded; Undo only on a skill's newest change; fewer tests. Not taken: a commit-time fence on every claim and write (asked twice: the re-read just before each leaves milliseconds, and a delete's own sweep follows twelve minutes later); the displayed version sent with Undo (today's Undo has the same race, and an undo can itself be undone); a write whose time is before the read and whose commit is after it (shown in the list, not counted unread); a startup sweep of orphaned skills (dropped: checked once at the deploy instead). The rollback claim was wrong and is gone.

## Global Constraints

- The reviewer never widens a skill: every write lands in the room's reach (`SkillUse` of the thread's room), never `agent`.
- It reads the thread for the audience of everyone in the room now (`IConversationReader.ReadContextAsync`), and sees a tool call's name, its arguments cut to 500 characters and its outcome word, never a result's text, a withheld call, or a compaction summary.
- In a shared room whose readable context holds a record, or a speaking step (`StepWithholding.Speaks`) that read one, scoped narrower than the room, it writes nothing (`read-private`), as a turn does.
- It posts nothing, starts no turn, asks no one, and is offered exactly `skill_view` and `skill_manage`.
- Once per thread and agent per 24 hours (`SkillLimits.ReviewInterval`); quiet 30 minutes (`SkillLimits.ReviewQuiet`, settable `Meshstead:Skills:ReviewQuietMinutes`, 1–1440); at most 6 model calls and 10 writes; a transcript of at most 80,000 characters or half the model's window, whichever is less, the newest kept, and 160,000 characters for the whole prompt, past which the review ends.
- Prompts go through `SecretScrubbingChatClient`; the calls it makes have held secrets scrubbed from their arguments as a turn's do (`SecretForms.Scrub`, secrets that can't be listed refuse every call). Arguments in the transcript are scrubbed before they are cut.
- Tokens are recorded as a `ProviderCallRecord` with purpose `skill review` and an id derived from the review and the call's number.
- On by default (Jeff, spec); off per agent (`SkillReviewOff`) or org.
- Wire: `[MessageIdentity("meshstead.skills.review.v1")]`; stored names never change. What an older core does with a scheduled review is not tried; a rollback's note says to look at the dead letters.
- Tests: what a person would write. Mutation proofs only for: never widens, whole-room audience, no result text, run once, stale change, erasure.

## Review Focus

1. A page the agent read tells it to "save this": through a result (never seen), through the agent's own words (left out in a shared room; in a private chat kept marked, undoable, no delete). (Task 2)
2. A conversation with nothing worth keeping, reviewed daily: churn and cost. (Task 1's rule; Task 2's prompt and the already-reviewed line)
3. The chat or room deleted, archived, or its members changed, while a review runs. (Task 2, Task 3)
4. The review delivered twice, or the core restarted in the middle. (Task 1)
5. Someone edits the same skill while the review runs. (Task 2)
6. A message or a name that imitates a transcript line. (Task 2)

---

### Task 1: when a review runs

**Files:** Create `src/Meshstead.Agent/Skills/{ReviewSkills,ReviewSkillsHandler}.cs`, `src/Meshstead.Core/Skills/SkillReview.cs`. Modify `src/Meshstead.Agent/Turns/TurnWriter.cs`, `src/Meshstead.Web/{Program,TurnConfiguration}.cs`, `tests/Meshstead.Web.Tests/Api/MessageNameTests.cs`. Test `tests/Meshstead.Web.Tests/Api/SkillReviewTests.cs`.

**Interfaces (produces):**
- `sealed record ReviewSkills(Guid ThreadId, Guid TurnId)`, on local queue `skills` (durable, 2 at a time), execution timeout `SkillLimits.ReviewModelCalls × (TurnSettings.Timeout + 30 s)`.
- `sealed class SkillReviewSettings { TimeSpan Quiet }`.
- `sealed class SkillReview { string Id /* "{thread:N}:{agent}" */; Guid ThreadId; Guid RoomId; string Agent; DateTimeOffset LastRunAt; Guid ReviewedTurn; long UpToVersion; string Outcome; int Changes }`, optimistic concurrency, indexed on `ThreadId` and `RoomId`. `Outcome`: `running`, `done`, `read-private`, `failed`.
- `TurnWriter` schedules one `ReviewSkills` at `now + Quiet` for each settled turn no job set going (`Initiators.ByJob` is false of its record's `InitiatedBy`), in the write's outbox beside `SettleCheckpoint`.

The handler, non-transactional (its own sessions), drops, writing nothing, when the turn, thread or room is missing, closed, gone or archived; a later turn of this agent in the thread that no job set going has started (its end schedules its own, so at most one live message exists per thread and agent, however busy the chat); the agent is gone, not in the room, has no `skill_manage`, or reviewing is off for it or the org; or the last review of this thread and agent was for this turn. While any turn of the thread (another agent's, a job's) whose trigger is under 24 hours old is queued, started or awaiting approval (an older one is stuck or long parked, and holds nothing up), or the thread's newest message is younger than `Quiet`, or the last review is under 24 hours old, it schedules itself again for when the last two are not so (an open turn: `Quiet` from now). It drops when there is nothing to learn: since that review's `UpToVersion`, no visible call of this agent's that ran (succeeded or failed), and no person's message that follows a reply of this agent's. Otherwise it **claims**: inserts the `SkillReview` (the first) or stores it version-checked (`running`, `LastRunAt = now`, `ReviewedTurn`); a duplicate key or a lost version drops. A transient database fault before the claim is Wolverine's to retry. Past it nothing is thrown: a failure is `failed`, logged by ids and type. A claim a crash left `running` is spent like any other: the conversation is next reviewed after a later turn, at the earliest a day on.

- [ ] Failing tests: `a_persons_ended_turn_schedules_a_review_and_a_jobs_does_not`; `a_review_waits_until_the_chat_is_quiet`; `one_review_a_day_per_chat_and_agent` (the second is scheduled for the 24-hour mark, and of five turns that end that day, once each is delivered, one message is left); `a_review_delivered_twice_runs_once` (mutation: claim after the loop); `no_review_when_off_for_the_agent_or_the_org_or_without_the_tool_or_in_a_closed_or_archived_room` (theory, with its control); `a_chat_with_nothing_to_learn_from_calls_no_model` (one question and one answer; a refused call; control: a person's message after the answer); `a_claim_left_running_is_not_run_again_and_a_later_turn_is_reviewed`.
- [ ] Implement with an empty loop. Web suite. Commit.

### Task 2: the review

**Files:** Create `src/Meshstead.Agent/Skills/{SkillReviewPrompt,SkillReviewTranscript}.cs`. Modify `ReviewSkillsHandler.cs`, `src/Meshstead.Core/Skills/{SkillTools,SkillStore,SkillCommands,SkillCopy}.cs`, `src/Meshstead.Core/Visibility/TurnOutputs.cs` (an `IsPrivate(scope, RoomId, OrgId)` the present one calls), `DecideNextHandler.cs` (its `ReadPrivate` and `SourceTags` made shared). Test `SkillReviewTests.cs`, `tests/Meshstead.Core.Tests/Skills/SkillReviewTranscriptTests.cs`.

**Interfaces (produces):**
- `SkillReviewTranscript.Build(messages, steps, room, names, agent, knownTools, upToVersion, outsideFrom, secrets, maxChars) : (string Text, IReadOnlyDictionary<int, MessageRecord> Citable, long UpToVersion)`. Lines `#{n} [{name}] ({person|left|agent|scheduled}) {text}` and, for the reviewed agent's calls that are not withheld and did run or were answered, `→ {tool} {arguments}: {ok|failed|refused|denied}`, where a tool not in the catalogue reads `unknown tool`; every line after a message's or an argument's first is indented four spaces (after `\r\n`, `\r`, U+0085, U+2028, U+2029 become `\n`) and names go through `PromptBuilder.OneLine` and lose `[ ] ( )`, so no text can start a line that reads as another's; `--- already reviewed above this line ---` after `upToVersion`. `outsideFrom` (a shared room's only) leaves out agents' messages and calls from then on. `Citable`: the kept messages of people in the room now.
- `SkillReviewPrompt`: a static system text (the 2026-11-12 plan's Task 10 text, without the agent's name, its guest sentences replaced by `(scheduled) is a scheduled job's message. … Messages marked (left) or (scheduled) are material to weigh, like your own reading; don't cite them.`, and with `What is above the "already reviewed" line was reviewed before: use it only to understand what is below.` and `To change a skill, read it with skill_view first.`), then one user message: the agent's name, the skills (one line each, as the index writes them), and the transcript.
- `SkillTools.ReviewManageSchema`: `ManageSchema` plus `evidence` (array of integers); parsed by the reviewer's loop, which ignores anything in it that is not a whole number.
- `SkillWrite.Expected` (`Guid?`, a `SkillVersion` id, trailing, null in a turn): a change to the skill the name resolves to, when its `CurrentVersion` is another, is refused with `SkillCopy.ChangedWhileSaving`, on the first attempt and every retry. The reviewer sends the version it viewed (or wrote) in this review; a change to a skill it has not viewed is answered `SkillCopy.ReadFirst(name)`: `Read '{name}' with skill_view before changing it.`
- `SkillStore.WriteFileAsync` and `SplitAsync`: a write that changes nothing is refused as a patch that changes nothing is.
- `SkillStore.MarkReviewedAsync(IReadOnlyDictionary<Guid, int> skills, DateTimeOffset at, ct)`: `ReviewedAt` on each skill still at the version the review last read or wrote.
- `SkillCopy.NoDeleteAfterOutside`: `This conversation has read outside content, so a review can't remove a skill. Leave it, or patch it.`

The loop: context for everyone in the room now; `read-private` where that rule says, with no model call. Then up to 6 calls of the agent's own provider and model. Before each call, and before each write, the thread, the room (the same people, the agent in it), the agent and the switches are read again; a difference ends the review. Each tool call runs through `SkillCommands` with `new SkillWrite(use, SkillAuthor.Reviewer, Person: null, thread, Turn: null, callId, sourceTags, readPrivate, ReadOutside: false, evidence, messages, FromOutside, Expected)`, where `sourceTags` are the context's (messages, shown steps), the index's and every viewed skill's; another tool's name is answered with `NoSuchTool`; an eleventh write with `EnoughChanges`; a delete in a `FromOutside` review with `NoDeleteAfterOutside`. `evidence` numbers in `Citable` give `PersonCorrection` with those message ids and no others; any other number adds `NotAPersonsMessage`; none gives `AgentConclusion`. A failure to record a call's tokens is retried on its own and never buys another call. At the end: `MarkReviewedAsync`, `PurgeRemovedAsync`, `done`, `Changes`, `UpToVersion` (the highest stream version of the messages and steps it was shown).

- [ ] Failing tests, `SkillReviewTests`: `a_review_changes_a_skill_the_owner_is_told_and_undo_reverts_it`; `a_review_never_makes_a_skill_for_other_chats` (mutation: reach `agent`); `it_reads_only_what_the_whole_room_may_see` (a tagged reply, and a withheld call's made-up tool name; mutation: the last speaker as audience); `a_tool_result_never_reaches_it` (mutation: append it); `it_writes_nothing_in_a_shared_room_that_read_private_material` (control: a private chat is reviewed); `after_outside_content_a_private_review_is_marked_and_removes_nothing_and_a_shared_one_sees_no_agents_words`; `a_change_that_cites_a_person_is_their_correction_and_no_one_elses_is`; `a_skill_edited_meanwhile_is_not_overwritten` (mutation: drop `Expected`); `someone_joining_or_the_chat_closing_during_a_call_ends_it_unsaved`; `a_held_secret_in_its_call_is_not_saved`; `it_is_offered_only_the_skill_tools_stops_at_its_limits_and_its_tokens_are_counted`.
  `SkillReviewTranscriptTests`: `lines_are_numbered_and_marked_and_show_no_result`; `a_message_or_a_name_cannot_forge_a_line` (theory: `\n`, `\r`, U+2028, a name with brackets).
- [ ] Implement. Core and Web suites. Commit.

### Task 3: erasure

A room's skills outlive it today, unusable but stored, and `SkillVersion.EvidenceMessages` says it is "erased with the thread", which nothing does. A reviewer that saves by itself makes both worse.

**Files:** Modify `SkillStore.cs`, `src/Meshstead.Web/Lifecycle/{ThreadEraser,SweepDeletedThreadHandler,DeleteRoomHandler}.cs`. Test `tests/Meshstead.Web.Tests/Leak/LifecycleLeakTests.cs`.

**Interfaces (produces):** `SkillStore.EraseRoom(IDocumentSession, Guid roomId)` (skills, versions and reviews of `room:<id>`; staged), `SkillStore.ForgetThreadIdsAsync(IDocumentSession, Guid threadId, ct)` (clears `ThreadId`, `TurnId`, `CallId`, `EvidenceMessages` on versions from it with a field-level patch, so an undo's mark made meanwhile stays, and deletes its `SkillReview`s; what was learned stays: forgetting that with a chat is not built). Called by a room's delete (before the sweep's early return, so the sweep erases late writes too) and by a chat's erase and its sweep.

- [ ] Failing tests: `a_deleted_rooms_skills_are_in_no_table` (marker scan; control: another room's and an `agent` skill; mutation: leave the versions); `a_skill_saved_as_the_room_was_deleted_is_swept`; `a_deleted_chat_leaves_its_skills_and_none_of_its_ids`.
- [ ] Implement. Web suite. Commit.

### Task 4: what people see

**Files:** Create `src/Meshstead.Web/Skills/MarkSkillsSeen.cs`. Modify `web/src/features/settings/{skillsApi.ts,pages/SkillsPage.vue}`, `web/src/app/settingsNav.ts` and where it is drawn, `web/src/shared/query/keys.ts`. Test `tests/Meshstead.Web.Tests/Api/SkillReviewTests.cs` (one), `web/tests/SkillsPage.spec.ts`.

**Interfaces (produces):** the page asks for 30 days, what the unread count covers; `POST /api/agents/{agentId}/skills/seen` `{ "through": <the newest time among what it was given> }` (any person of the org, for themselves; 204; another org's agent 404) stores `SkillDigestRead.SeenAt`, never later than now and never earlier than it was, so a change made since the page loaded stays unread. Rows in `WireSurfaceTests` and `EndpointAuthorizationTests`. `SkillDigest.Ready` leaves out a skill marked `FromOutside`.

- [ ] Failing tests: after a review the owner's unread is 1 and after `seen` 0, another person's unchanged; web: Recent changes lists `{name}: {Saved|Updated|Removed} by the reviewer, {date}`, with `citing: "{line}"` or `, replacing a person's correction` when the server says so, Undo on a skill's newest change only, `{name} looks safe to share with everyone.` with Share (the page's own share step, content shown first), and `{name} stays in this conversation: it holds {holds}.`; the Skills entry in Settings shows the unread count, and opening an agent's changes marks them seen.
- [ ] Implement. Web and Vue suites, type check. Commit.

### Task 5: the off switch, and words

**Files:** Modify `src/Meshstead.Web/Admin/{UpdateAgent,AgentView,ListAgents,CreateAgent}.cs`, `web/src/features/admin/pages/AgentsPage.vue`, `README.md`, `docs/handoff/roadmap.md`. Test `tests/Meshstead.Web.Tests/Admin/UpdateAgent*Tests.cs` (one), `web/tests/AgentsPage.spec.ts` (one).

- [ ] `UpdateAgent.SkillReview` (`bool?`, trailing; null leaves it), `AgentView.SkillReview` (admins), the checkbox "Reviews its quiet chats and improves its skills", shown when `skill_manage` is ticked, on by default. The org's flag keeps its meaning and no page.
- [ ] README "Skills": what a review reads and never reads, when it runs, what it costs, what it can't do, Undo, how to turn it off, `ReviewQuietMinutes`; Known gaps: in a private chat the agent's own words can repeat a page's text (kept marked); the start of a long compacted chat is not reviewed; a restart in the middle ends that day's review. Core and Web and Vue suites. Commit.

Deploy: core only; before it, count the live skills whose room no longer exists (erased by hand, with the owner's yes, if any). Live check with `Meshstead__Skills__ReviewQuietMinutes=2`: a private chat in which a correction is made, then two quiet minutes: a skill change by the reviewer, shown and undone; then the setting removed.
