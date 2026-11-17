# Engaged Agents Can Work: Implementation Plan

> **Superseded:** replaced by `2026-11-14-engaged-agents-simplified.md`, which was executed; the status lines below are stale (Tasks 2-10 were never started under this plan).

> **Status: revised 2026-11-14 after Fable's plan review** (`.superpowers/sdd/2026-11-14-engaged-agents-can-work/plan-review-fable.md`: APPROVE WITH CHANGES, M1-M6 and shoulds 1-7, all applied; see "Rulings on Fable's plan review"). Written on `fix/optional-turn-approval-copy` (worktree `porchlight-wt/optional-approval-copy`, on `origin/dev` `d690a09`).
>
> **Task 1 is implemented** as `316a6b3` and is under Opus review. Task 1b is its small follow-up. Tasks 2-10 are not started.
>
> The design and its rulings are in the ledger `.superpowers/sdd/2026-11-14-optional-approval-copy/`:
> - `design-sole-person-approvals-and-anchor.md` (v1 to v4, with the owner's rulings 1 to 3);
> - `design-review-fable.md` (Fable's final design review of v4).
>
> Where this plan departs from a Fable item it says so and why ("Departures", near the end).

> **For agentic workers:** REQUIRED SUB-SKILL: use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task by task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal.** Group rooms where several people work with several agents, for example a builder agent and a QA agent doing software work. An agent a person has engaged (named earlier, or brought in by the sole-person rule) can use its full capability on an untagged follow-up from any member, and its approval cards go to the person who wrote that message. Unaddressed chatter does not spin up work. A card on a turn nobody named is short-lived. As a first, separate deliverable, a turn is anchored to the message it answers. That fixes the live bug where Bill answered an old question when he was greeted.

**Architecture.**
- **Capability follows engagement; `Mode` keeps only the pass semantics** (owner ruling 2).
  - An Optional turn starts only while its agent is engaged (`ThreadClaim.cs:126`). So every Optional turn that runs is an invited agent.
  - Such a turn gets what a Required turn gets: every tool, approval cards to the speaker, "allow for this turn" and standing rules (ruling 3).
  - `Mode` still decides: passing, `stay_quiet`, the not-engaged and superseded skips at start, the debounce, and no streaming.
- **What "while engaged" means for a turn already working** (ruling M1, for the owner to see):
  - A turn that has **acted** is stopped only by a person's **Send away** (`thread.Dismissed`). An idle or drift lapse lets it finish.
  - A turn that has **not acted** ends on any loss of engagement, with the true reason: "sent-away" when dismissed, otherwise "not-engaged". The words for "not-engaged" never say "sent away".
- **Four server-side guards** replace the old blanket limits (Read tools only, and `Approvals.OptionalTurn`):
  1. Engagement is re-checked under the thread lock wherever capability is used: the write that sends a step's calls, the approval handler, and a person's grant.
  2. A turn that has acted never ends invisibly or unsettled.
  3. One agent acts per message: the one-writer guard.
  4. Before a turn has acted: its card is short-lived; an unapproved card ends the turn quietly; a newer message withdraws it. Send away withdraws the agent's cards whether or not its turn has acted.
- **Two stored facts** (see "Stored facts"). Both are additive, trailing and optional.
  - **"Acted"**: the turn ran a changing call, or one of its approvals was granted. It decides the card's life, the quiet end, supersede, settling and the failure audience.
  - **"Changed"**: the turn ran a changing call. It decides the one-writer guard and the "made changes" wording (ruling M2).
  - Before it has acted, an Optional turn is a listener deciding whether to join in. After that, it is doing work a person will want finished and accounted for.
- **A Required (named) turn is unchanged in every respect** (ruling 4). Every new rule is keyed on `Optional`, and each task has a Required control.
- **The turn anchor (change C)** is tail-only prompt copy, built from the audience-filtered history. It is independent of the rest and shipped first (Task 1).

**Tech stack.** .NET 10, WolverineFx 6.64.0, Marten 9.59.0, Microsoft.Extensions.AI, xunit.v3 + Shouldly + Alba, Vue 3 + Vitest. No new package.

**Spec.** Design v4 plus rulings 1 to 3 (appended to `design-sole-person-approvals-and-anchor.md`), Fable's design review, and Fable's plan review. These rulings are not to be reopened:
1. cards go to the SPEAKER in any room;
2. capability follows ENGAGEMENT, and Mode keeps only pass semantics;
3. engaged agents may use standing rules and turn allowances;
4. a Required turn is unchanged;
5. Fable's required items are binding unless this plan gives a reason.

---

## The ask

The owner's intent: group rooms with several humans collaborating, for example a builder agent and a QA agent doing software work. An invited (engaged) agent must be able to use its full capability on an untagged follow-up from any member, with approvals going to the person who wrote that message. Unaddressed chatter must not spin up work. Turns nobody asked for get short cards. "A level of multi person and multi agent conversation that no one else offers."

Evidence: production thread `e836eb9e`, 2026-11-14.
- **11:39.** The owner was alone in a room with `bill` and `scout`, and asked "What's the latest php release?" naming nobody.
  - Both agents got an Optional turn.
  - Scout's `web_fetch` was refused three times with `Approvals.OptionalTurn`.
  - Scout told him to "re-ask with approval".
  - His verdict: "feels broken".
- **11:40.** He sent Scout away and said "Hey guys". Bill's turn on that greeting fetched php.net and answered the php question. Verdict: broken.

## Survey (`d690a09` + `bc76742`; every row read in the file)

| Fact | Evidence |
|---|---|
| An Optional turn is offered Read tools only. That is decided outside the lock, and the step write refuses any tool that was not offered. | `DecideNextHandler.cs:110-112`; refusal `:497` |
| An Optional turn is refused every approval, before any cover is looked up. A null mode reads as Optional there. | `ApprovalHandlers.cs:350-359` (`:351`) |
| After that, the refusal chain is: cannot-run, archived, gone, speaker left, someone else's target. Then come the covers (allowance, standing rule), then the card. | `ApprovalHandlers.cs:352-419` |
| A card lives `settings.ApprovalLifetime` (default 24 h, `Meshstead:Approvals:ExpireHours`), and its `ExpireApproval` is scheduled at `ExpiresAt`. Nothing validates the lifetime. | `ApprovalHandlers.cs:419,457`; `RunTurn.cs:62-68`; `TurnConfiguration.cs:21-31` |
| A decline appends `ApprovalDecided`, the denied `ToolCallCompleted`, and `MoveOnAsync`; the model is then told. A grant runs the tool, with no engagement check. A grant of an unchecked call is converted to a decline. | `ApprovalHandlers.cs:135-136,146-185` |
| The endpoint checks expiry itself. | `ApprovalDecisions.cs:51` |
| `ExpireApproval` carries a `Reason`. Its handler decides under the lock from the scene. A reason that does not apply gives `NotFound`, and nothing is written. | `TurnSteps.cs:48`; `ApprovalHandlers.cs:538-563` |
| Engagement is tested at start and when an Optional reply is posted ("sent-away"), and nowhere in between. | `ThreadClaim.cs:126-136`; `DecideNextHandler.cs:340-345` |
| Engagement ends on a person's post when the agent has been idle 60 min, or after 15 people's messages that did not name it. Only being named, or the agent's own post, resets the count; tool steps do not. `Dismissed` holds only Send-away endings, and naming the agent clears it. | `Addressing.cs:50-51`; `ConversationThread.cs:27,108-134` |
| `LastQueued[agent]` is the newest trigger queued for that agent, by any person. | `ConversationThread.cs:29,120`; `PostMessage.cs:69-75` |
| A parked turn holds nothing. `ResumeAsync` tests only the status. "Superseded" is tested only at start. | `ThreadClaim.cs:153-179`, `:186-204` |
| `TurnWriter.Settled` settles only `TurnCompleted`/`TurnFailed`. `SettleAsync` is a no-op for a turn with no checkpoint. | `TurnWriter.cs:104-105`; `CheckpointStore.cs:194-201` |
| Failure notices go to admins only for an Optional turn, at **six** sites. | `DecideNextHandler.cs:89,426`; `ApprovalHandlers.cs:524`; `CompactThreadHandler.cs:216-217`; `ITurnNotifier.cs:81-90` via `InterruptedTurn` from `ThreadClaim.cs:110,202` and `CheckTurnHandler.cs:63` |
| An Optional turn shows no bubble at start. Resume shows one unconditionally. An Optional end without a post sends no `turnCompleted`. | `RunTurnHandler.cs:95`; `ApprovalHandlers.cs:528`; `DecideNextHandler.cs:367,375` |
| The client clears a bubble on `messagePosted`, `turnCompleted` or `turnFailed`. It **drops a `turnFailed` for a turn with no bubble**, and never shows `expiresAt`. `turnCompleted` reloads checkpoints. | `web/src/features/chat/store.ts:159-190`; `ApprovalCard.vue` |
| A call's tool effect is known only when its step is decided. | `DecideNextHandler.cs:457,501`; `TurnStepEvents.cs:20`; `TurnRecord.cs:13-91` |
| The projection removes a completed call at `TurnRecord.cs:143`, so it must read the open call (tool, `Changes`, target) before that line. | `TurnRecord.cs:142-146` |
| Every field added to a stored event or document so far has been a trailing optional property, with an old-row pin. | `TurnStepEvents.cs` doc comments; `AddressingApiTests.a_thread_saved_before_dismissals_were_remembered_loads_with_none_and_still_works` (`6b91dd6`) |
| `TurnLoader` already loads the other agents' `TurnRecord`s on the trigger, for an Optional turn with mates. | `TurnLoader.cs:92-98` |
| The tail is `Tail` + anchor (Task 1) + `OthersNote` + the listening block. History on an Optional turn keeps later messages. | `PromptBuilder.cs:143-154`; `PromptHistory.cs:19-41` |
| Only `PostMessage` queues a turn. `SendAway` returns `(IResult, EngagementChanged?)`. | `PostMessage.cs:41-78`; `SendAway.cs:21-31` |
| These pinned tests change meaning: `ApprovalTests.an_optional_turn_never_asks_for_approval`, `TurnAllowanceTests.a_listening_turn_gets_no_allowance`, `StandingApprovalTests.a_rule_never_approves_on_a_listening_turn`, `WebFetchProvenanceTests.a_listening_turn_cannot_fetch_a_composed_address`. | `:652`, `:589`, `:645`, `:430` |
| Test seams: `FakeChatClient.OfferedTools` and `BlockNextCall`; the test tools `write_tool` (Write, no card), `danger_tool` (Destructive, always a card) and `web_fetch` with composed addresses (Read, card); seeding a turn by appending its events; the lock helpers `WaitingOnLockAsync` and `UntilWaitingOnLockAsync`. | `FakeChatClient.cs:40-64`; `TestTools.cs`; `ApprovalTests.cs:663-671`; `LockWaits.cs:20,34` |

## Stored facts (all additive, trailing, optional)

| Field | Set where | Read where | Old rows |
|---|---|---|---|
| `RequestedCall.Changes` (`bool`, default `false`). The call was **sent**, not refused, and its tool's effect is not `Read`. | `DecideWithCallsAsync`, inside the write, from the `refusals` list that decides what is sent (`DecideNextHandler.cs:493-503`). | Copied by the projection to `OpenCall.Changes`. | `false`. Every call stored so far on an Optional turn was Read-only. |
| `OpenCall.Changes` (`bool`, default `false`). | `TurnRecordProjection`, `TurnStepDecided` case (`TurnRecord.cs:128-129`). | `TurnActs.Claims`, `MayHaveActed`, and the `Changed` rule. | `false`. |
| `OpenCall.Target` (`string?`, default `null`). The scope the call acts on, as the tool found it. | Projection, `ApprovalRequested` case (`TurnRecord.cs:147-155`), from `ApprovalRequested.Target`. | Copied to `ActedCall.Target`. | `null`. |
| `TurnRecord.Acted` (`bool`, default `false`). The turn ran a changing call, or one of its approvals was granted. | Projection. Set by an `ApprovalDecided { Granted: true }` for any of its calls (every mode, covers included). Also set by a `ToolCallCompleted` whose open call has `Changes`, with outcome `Succeeded` or `Failed`; a run that failed may have half changed things, and "waited too long to start" counts too, which is conservative. Read the open call **before** the `RemoveAll` at `:143`. `Denied` and `Refused` never set it. | `TurnActs`: card life, quiet end, supersede, settle, failure audience, bubble on resume, the trace, the step-limit failure, and the M1 stop rule. | `false`. |
| `TurnRecord.Changed` (`bool`, default `false`). The turn ran a changing call. | Projection, at the `ToolCallCompleted` point only: an open call with `Changes`, outcome `Succeeded` or `Failed`. A grant never sets it. | `TurnActs.Claims` (one writer), and the trace's wording. | `false`. |
| `TurnRecord.ActedCalls` (`List<ActedCall>`, default `[]`), with `ActedCall(int Step, string CallId, string Tool, string? Target, string Outcome, bool Changes)`. This is the structured trace. | Projection, at the two points that set `Acted`. A grant adds the call with `Outcome = "granted"`, the open call's `Target` and its `Changes`. A completion that `Succeeded` or `Failed` of a call already listed, or of a `Changes` call, sets that entry's `Outcome` to `"succeeded"` or `"failed"`, adding the entry if it is not there. | Nothing in this plan. A later "view details" reads it by the turn id on the trace message (`MessagePosted.TurnId`). | Empty. |
| `ApprovalRequested.Unnamed` / `PendingApproval.Unnamed` (`bool`, default `false`). The card's turn is Optional, and its agent was not named, even plainly. | `ToolApprovalNeededHandler.Asked` (Task 8). | `ApprovalView.Unnamed` → the card's wording. | `false`. |

**Why `Changed` is separate from `Acted` (ruling M2).** A granted `web_fetch` is acting, since a person said yes, but it is not a change.
- If one fact served both, a listener whose only act was an approved fetch would post "I made changes…".
- It would also make that agent the message's one writer. Worse, it would strip the writing agent when the fetch was granted later.

`Claims` keys on `Changed` (and on open changing calls), so another turn cannot go from not-claiming to claiming while this one holds the thread.

**Why `ActedCalls` (owner note).** A bare "changed things" trace is not valuable enough. The owner later wants "view details" with a diff. That view is not built here. The trace is recorded so that it can grow into one: tool, call, step, target (known for every call that asked for a card) and outcome. Paths and contents are not recorded:
- each call's scrubbed arguments are already stored on its step (`RequestedCall.ArgumentsJson`), by call id;
- a diff needs the sandbox to keep the before and after state (see "Not in scope").

**Why the flags are per call and not one step-level flag.** A step-level "sent a non-Read call" flag cannot tell a call that ran from one that only asked for a card.

`TurnActs` (new, `src/Meshstead.Core/Rooms/TurnActs.cs`, pure):
- `IsOptional(r)` = `(r.Mode ?? TurnMode.Required) == TurnMode.Optional`
- `HasActed(r)` = `r.Acted`
- `Claims(r)` = `r.Changed || r.OpenCalls.Any(o => o.Changes)`
- `QuietEndable(r, callId)` = `IsOptional(r) && !r.Acted && r.OpenCalls.Where(o => o.CallId != callId).All(o => o.AwaitingApproval)`
- `TellsEveryone(r)` = `!IsOptional(r) || r.Acted`
- `MayHaveActed(r)` = `r.Acted || r.OpenCalls.Any(o => o.Changes && !o.AwaitingApproval)`. This is for an interrupted turn, whose changing call is typically still open (ruling M3).
- `StopsFor(r, ConversationThread t)` (ruling M1) is null when the turn may go on, else a `(Reason, Words)` pair:
  - an acted turn: `t.Dismissed.Contains(r.Agent)` gives `("sent-away", Approvals.SentAway)`, otherwise null;
  - an unacted Optional turn: `t.Dismissed.Contains(r.Agent)` gives `("sent-away", Approvals.SentAway)`; otherwise `!t.Engaged.ContainsKey(r.Agent)` gives `("not-engaged", Approvals.NotEngaged)`; otherwise null;
  - a Required turn: null.

**No new event type, document, message type or schema change.** These free-text reasons gain values:
- `TurnPassed.Reason`: "denied", "expired", "owner-left", "room-archived", "unchecked", "superseded", "sent-away", "not-engaged";
- `ApprovalDecided.Reason`: the same, without "not-engaged";
- `ExpireApproval.Reason`: "superseded", "sent-away".

## Fable's items, mapped

| Item | Task | Note |
|---|---|---|
| Design must 1, engagement under the lock | 4 (step write), 5 (approval handler), 6 (grant path, M4) | M1 applies in all three. |
| Design must 2, acted turns settled and visible | 3, 4 | D2. The wording keys on `Changed` (M2). |
| Design must 3, one writer per message | 9 | Ships with the full offering (D1). The predicate is `Claims` (D3, M2). |
| Design must 4, supersede only an unacted turn | 6 (5 at ask time) | |
| Design must 5, short card and quiet end before acting | 5 (setting: 2) | |
| Design must 6, visible work, no stuck bubble | 3 (9 for the bubble when it acts) | D4; the six notice sites (M3); acted failures are shown without a bubble (should 3). |
| Design must 7, covers | 5 | |
| Design must 8, the card's wording and expiry | 8 | Before the full offering (should 1). |
| Design must 9, the tail sentence | 7 (wired in 9) | |
| Design musts 10-12, the anchor | 1 (+1b) | |
| Design should 1, one card before acting | 5 | The second ask is refused and the turn goes on (plan should 2). |
| Design should 2, Send away withdraws | 6 | Now for acted turns too (M4). |
| Design should 3, remove `OptionalTurn` and B | 5 | D6. |
| Design shoulds 4-6 | 1 (and 7 for the acting sentence) | |
| Design should 7, drift | Declined | D7 and Risks. M1 handles the opposite problem. |
| Plan review M1-M6, shoulds 1-7 | see "Rulings on Fable's plan review" | |

## Global Constraints

- **Branches and PRs.**
  - **PR A:** this branch, `fix/optional-turn-approval-copy`. It holds `bc76742` (change B, accurate until Task 5), Task 1 (`316a6b3`) and Task 1b.
  - **PR B:** Tasks 2-10, on `feat/engaged-agents-can-work`, from a freshly fetched `origin/dev` **after PR A has merged**. Tasks 7 and 9 edit the tail that Task 1 changes. **Never branch from this branch.**
  - Every task is one or more commits, and the suite is green after each. Each commit is a safe deploy point.
  - Never push `dev` or `main`, never merge, never deploy. Work in worktrees.
- **Model policy (ruling M6: Pi is not used).**
  - **[Opus]** implements the locking, authority and persistence tasks: 3, 4, 5, 6 and 9.
  - **[Sonnet]** implements the prompt, config, client and docs tasks: 1, 1b, 2, 7, 8 and 10.
  - **Opus reviews every task before the next starts.** Fable has reviewed this plan.
- **Read the skills before Wolverine or Marten code:**
  - `wolverine-http-fundamentals`, `wolverine-handlers-fundamentals` and `wolverine-observability-code-generation` (Task 6);
  - `marten-projections-multi-stream` (Task 3);
  - `marten-integration-testing`.

  Where they disagree: the pinned version's docs win, then the XML docs under `~/.nuget/packages/wolverinefx*/6.64.0` and `marten/9.59.0`. Record the ruling.
- **The idiom plan's Template notes are binding** (`2026-11-13-wolverine-idiom-cleanup.md`):
  - lock-after-gate (note 24);
  - `[NotBody]` on every parameter `Load` supplies;
  - one endpoint per file;
  - "a failed commit sends nothing" for each kind of message an endpoint or handler returns (note 45);
  - read-under-the-lock tests in the I1 shape (notes 27 and 52), waiting with `UntilWaitingOnLockAsync` (`LockWaits.cs:34`);
  - never stand on a time edge: back-date the stored state instead (note 44);
  - `PlayScheduledMessagesAsync` ignores delays, so assert `ScheduledTime` (note 53);
  - verify every named mutation before citing it (note 26);
  - check each premise against the origin code (note 29).
- **Test-first, with risk-based mutation proofs** (owner ruling 2026-11-13).
  - **Locking, persistence, privacy and security code** (Tasks 3, 4, 5, 6, 9, and Task 8's stored field) gets **a named mutation for every guarded line**, each turning a named test red; the report quotes both.
  - **Plain code** (Tasks 1, 1b, 2, 7, Task 8's client half, and Task 10): the implementer proves the key lines named, and the reviewer samples.
  - "A test that cannot fail on the bug it is named for is a finding, not a nit."
  - Copy is pinned case-sensitively (`ShouldBe`/ordinal). Where an expectation is built from a constant, one test pins the literal.
  - A test that asserts "X was not sent" asserts on `Tracked.Sent` or `Tracked.Scheduled`, never only on a downstream effect that another guard also produces.
- **Where tests run, always in the foreground.**
  - Core: `dotnet test --project tests/Meshstead.Core.Tests`.
  - Web, one class: `/home/jeff/source/porchlight/.superpowers/remote-test.sh <worktree> tests/Meshstead.Web.Tests --filter-class "*Name*"`. The harness backgrounds a run after about 180 s: watch the pid and output to the end, and never end a turn "waiting".
  - Front end: `cd web && npx vitest run tests/<File>.spec.ts`, then `npm run typecheck`.
  - **Before every commit:** the full Web suite, plus Core and `npm test` when they changed.
  - Known flake: `ChatDeleteTests.a_failed_erase_logs_no_path_and_finishes_when_tried_again`. Run it alone before concluding.
  - Mutations: run each in a fresh scratch worktree with a unique name. Remove it, and `~/remote-tests/<prefix>-*`, afterwards (note 40).
  - No new `Task.Delay`. Use tracked sessions, and the hub test client (`HubTests`).
- **Codegen, with a baseline (plan should 5).** `src/Meshstead.Web/Internal/Generated/` is gitignored, so there is nothing to diff unless you make a baseline.
  - **Before** a task's first change, run `rm -rf src/Meshstead.Web/Internal/Generated && (cd src/Meshstead.Web && dotnet run -- codegen write)` and copy the folder to the scratchpad.
  - **After** the task, run it again (it must exit 0) and `diff -r` against the baseline.
  - Task 6 changes a signature (`SendAway.Post`). Its diff must show only the SendAway chain, and the report quotes the cascade lines.
  - Every other task's diff must be empty.
  - Production runs Static with `AssertAllPreGeneratedTypesExist`. `deploy/Dockerfile:22` regenerates.
- **Wire and stored compatibility.**
  - No route, verb or status changes.
  - Additions:
    - the hub event `turnEnded {turnId, threadId}` (Task 3);
    - the field `everyone` on the `turnFailed` payload (Task 3);
    - the field `unnamed` on `approvalRequested` and on the `GET /api/threads/{id}/approvals` items (Task 8).
  - Stored additions are only those in "Stored facts", each with an old-row pin and an unknown-member pin.
  - No message type is added (`MessageNameTests`).
- **The head stays byte-stable.** Every prompt change is in the tail, except `SummaryPrefix` (Task 1): one cache miss on threads with a summary.
- **A Required turn is unchanged.** Each task that touches a turn path has a Required control.
- **Test data.** No personal names in new test data beyond the fixtures'. New agents are `ada`, `sage` and `scout`. No new package.
- **Commits** are `feat(turns): …`, `feat(approvals): …`, `feat(web): …` or `test(…): …`. Each body is a few `-` bullets, ending with `Claude-Session: https://claude.ai/code/session_01HwjZkVerD1h1gUTEJYzTox`.

## Review Focus (for every Opus review)

1. **An unengaged agent changing something.** The cases: sent away between the model call and the commit; sent away while parked; a grant landing after Send away; idle or drift ended at the post. Covered by tests 2 and 3 (Tasks 4 and 5) and by Task 6's send-away and grant tests.
2. **A working turn stopped by a lapse nobody chose (M1).** The drift rows in Tasks 4, 5 and 6.
3. **An acted turn that ends unseen or unsettled.** Every Optional end: `stay_quiet`, step limit, reply dropped, stopped at the step write, quiet end, failure, interrupted (all six notice sites). Covered by tests 5 and 6 (Task 3) and test 2 (Task 4).
4. **Two writers on one message, or a reader mistaken for a writer (M2).** Covered by test 8 (Task 9).
5. **A card that outlives its reason.** Supersede, send-away, expiry, approval after `ExpiresAt`, and a grant racing a withdrawal. Covered by tests 9, 12 and 13 (Tasks 5 and 6).
6. **A Required turn that changed.** The controls in every task.
7. **The person's words in the trusted tail unquoted.** Test 18 (Tasks 1 and 1b).

## File Structure

```
src/Meshstead.Agent/Turns/PromptBuilder.cs        T1 anchor, SummaryPrefix; T1b delimiters; T7 ActingNote, Build(..., mayChange)
src/Meshstead.Web/Admin/AgentPlatformPrompt.cs    T1 anchor in tailExample; T7 listeningExample
src/Meshstead.Agent/Turns/RunTurn.cs              T2 TurnSettings.OptionalApprovalLifetime, ApprovalProblem()
src/Meshstead.Web/TurnConfiguration.cs            T2 Meshstead:Approvals:OptionalExpireSeconds, validation
src/Meshstead.Core/Rooms/TurnStepEvents.cs        T3 RequestedCall.Changes; T8 ApprovalRequested.Unnamed
src/Meshstead.Core/Rooms/TurnRecord.cs            T3 Acted, Changed, ActedCalls, ActedCall, OpenCall.Changes/.Target, projection
src/Meshstead.Core/Rooms/TurnActs.cs              T3 (new)
src/Meshstead.Agent/Turns/TurnTraces.cs           T3 (new) the fixed lines an acted turn leaves
src/Meshstead.Agent/Turns/DecideNextHandler.cs    T3 ends; T4 engagement at the step write; T9 offering, one-writer guard, bubble
src/Meshstead.Agent/Turns/TurnWriter.cs           T3 Settled includes TurnPassed
src/Meshstead.Agent/Turns/ITurnNotifier.cs        T3 TurnEnded; InterruptedAsync audience
src/Meshstead.Agent/Turns/ThreadClaim.cs          T3 InterruptedTurn.Acted (required)
src/Meshstead.Agent/Turns/CheckTurnHandler.cs     T3 InterruptedTurn.Acted (required)
src/Meshstead.Agent/Turns/CompactThreadHandler.cs T3 failure audience
src/Meshstead.Agent/Turns/ApprovalHandlers.cs     T3 resume; T5 refusal chain, life, quiet end, one-ask; T6 grant→decline, ExpireApproval reasons
src/Meshstead.Agent/Turns/TurnLoader.cs           T9 LoadedTurn.AnotherClaims
src/Meshstead.Web/Chat/HubTurnNotifier.cs         T3 turnEnded, turnFailed.everyone; T8 unnamed
src/Meshstead.Web/Chat/PostMessage.cs             T6 cascade ExpireApproval("superseded")
src/Meshstead.Web/Chat/SendAway.cs                T6 returns OutgoingMessages  ← signature change, codegen
src/Meshstead.Core/Rooms/ConversationThread.cs    T8 PendingApproval.Unnamed
src/Meshstead.Web/Chat/ApprovalView.cs            T8 Unnamed
web/src/features/chat/{store.ts,types.ts,components/ApprovalCard.vue}   T3 turnEnded, bubble-less acted failure; T8 card
README.md                                          T10
```

## Task list (order, model, risk, ship safety)

| # | Task | Model | Risk | Depends on | Safe alone? |
|---|---|---|---|---|---|
| 1 | The turn anchor (C), musts 10-12, shoulds 4-6. **Done: `316a6b3`, in review.** | Sonnet | LOW-MED | none (PR A) | Yes. It fixes the live bug. |
| 1b | Two more quote characters neutralised in the anchor (plan should 7) | Sonnet | LOW | 1 | Yes |
| 2 | `OptionalApprovalLifetime`: the setting, its key, validation | Sonnet | LOW | none | Yes. Unused until 5. |
| 3 | The acted and changed facts, and how an acted Optional turn ends (musts 2, 6; M2, M3) | Opus | HIGH | none | Yes. No Optional turn can act yet. |
| 4 | Engagement re-checked at the step write (must 1a; M1) | Opus | HIGH | 3 | Yes. It only refuses more. |
| 5 | Approvals on Optional turns: engagement and supersede at ask, one ask, short life, quiet end, covers; remove `OptionalTurn` | Opus | HIGH | 2, 3 | Yes. Read tools only; cards bounded at 60 s. |
| 6 | Supersede by a newer message; Send away withdraws every card; a grant for a dismissed agent declines (must 4, should 2; M1, M4) | Opus | HIGH | 5 | Yes |
| 7 | The tail sentence (must 9) and the admin listening example | Sonnet | LOW | PR A merged | Yes. Inert until 9. |
| 8 | The card: countdown, expired and withdrawn lines, "didn't name it" (must 8) | Sonnet | MED | 5, 6 | Yes |
| 9 | Full tools on engaged turns, the one-writer guard, the bubble when it acts (must 3, must 6 rest; tests 1, 8, 14) | Opus | HIGH | 3-8 | Yes. This is the feature. |
| 10 | README and docs | Sonnet | LOW | 9 | Yes |

The card task comes before the full offering (plan should 1). That way no full-capability card ships without saying the agent was not named.

---

### Task 1 [Sonnet]: The turn answers the message it is about (change C). DONE as `316a6b3`

The spec as implemented: the anchor sentence, its placement after "## This turn", the quote taken from the filtered history by trigger id, the delimiter neutralised, `Capped(…, 80)`, no anchor without mates or when the quote is empty, the new `SummaryPrefix`, `tailExample`, and tests 17-20 (anchor part). The exact text and tests are in `316a6b3` and its Opus review; where they differ from this plan, they win.

For reference, the anchor is:

`This turn is about {speaker}'s message that starts: "{quote}" (their words, quoted). A reply from you answers that message. Don't go back to an earlier request, answered or not, unless that message asks for it.` (As shipped by Task 1b; the first draft said "this message" twice.)

### Task 1b [Sonnet]: Two more quote characters in the anchor (plan should 7)

**Files:** `PromptBuilder.cs` (the anchor's delimiter set) and `tests/Meshstead.Core.Tests/PromptBuilderTests.cs`.

- [ ] Add these to the characters replaced by `'` in the quote: U+FF02 (`＂`, fullwidth quotation mark), U+301D (`〝`), U+301E (`〞`) and U+301F (`〟`). A model can read each of them as a closing quote.
- [ ] Add one row per character to the hostile-trigger theory (`a_hostile_trigger_is_one_quoted_line_that_cannot_close_its_quote`, or its name as shipped in `316a6b3`). Each row asserts that the character does not appear in the quote, and that the quote is followed only by `" (their words`.
- [ ] Sampled mutation: drop U+FF02 from the set, and its row goes red.
- [ ] Run Core and the full Web suite. Commit: `fix(turns): the anchor's quote cannot be closed by a fullwidth or CJK quotation mark`.

### Task 2 [Sonnet]: The short card's lifetime: setting, key and validation

**Files:** `src/Meshstead.Agent/Turns/RunTurn.cs` (`TurnSettings`), `src/Meshstead.Web/TurnConfiguration.cs`, and `tests/Meshstead.Web.Tests/Api/TurnConfigurationTests.cs`.

**Interfaces.**
- `TurnSettings.DefaultOptionalApprovalLifetime = TimeSpan.FromSeconds(60)`.
- `public TimeSpan OptionalApprovalLifetime { get; set; } = DefaultOptionalApprovalLifetime;`. **The initialiser is required** (plan should 6): tests build `TurnSettings` directly, and a zero default would make every card expire at once.
- `public string? ApprovalProblem()` returns null, or one sentence when any of these fails:
  - `ApprovalLifetime` is positive;
  - `OptionalApprovalLifetime` is positive;
  - `OptionalApprovalLifetime` is not longer than `ApprovalLifetime`.
- `TurnConfiguration.Read` reads `Meshstead:Approvals:OptionalExpireSeconds` (int, default 60).
- `Validate` throws, naming `Meshstead:Approvals:OptionalExpireSeconds` or `Meshstead:Approvals:ExpireHours`.

- [ ] **Tests:**
  - `a_new_turn_settings_has_a_one_minute_short_card_life` (`new TurnSettings().OptionalApprovalLifetime == 60 s`);
  - `the_short_card_life_is_read_from_its_key` (90 gives 90 s);
  - `a_short_card_life_equal_to_the_long_one_is_accepted` (86400 with `ExpireHours` 24);
  - theory `a_card_life_that_cannot_hold_stops_startup_naming_its_key`, where each row asserts the key is in the message (ordinal). Rows:
    - `OptionalExpireSeconds` 0;
    - `OptionalExpireSeconds` −5;
    - `OptionalExpireSeconds` 86401 with `ExpireHours` 24;
    - `ExpireHours` 0.
- [ ] **Sampled mutations:**
  - `>=` in place of `>` on the cap: the equal row goes red;
  - the cap removed: the 86401 row goes red;
  - the initialiser removed: the default test goes red.
- [ ] Codegen baseline diff: empty. Run the full Web suite. Commit: `feat(approvals): a setting for how long a card on a turn nobody named waits`.

### Task 3 [Opus]: The acted and changed facts, and how an acted Optional turn ends

**Why.** Musts 2 and 6, and rulings M2 and M3, all land before any Optional turn can act. Nothing in this task makes an Optional turn act, so its tests seed acted turns from events.

**Files.**
- Modify:
  - Core: `TurnStepEvents.cs`, `TurnRecord.cs`;
  - Agent turns: `DecideNextHandler.cs`, `TurnWriter.cs`, `ITurnNotifier.cs` (+ `NullTurnNotifier`), `ThreadClaim.cs`, `CheckTurnHandler.cs`, `CompactThreadHandler.cs`, `ApprovalHandlers.cs` (`ResumeTurnHandler` only);
  - `HubTurnNotifier.cs`;
  - `web/src/features/chat/store.ts`, `types.ts`.
- Create: `src/Meshstead.Core/Rooms/TurnActs.cs`, `src/Meshstead.Agent/Turns/TurnTraces.cs`.
- Tests:
  - `tests/Meshstead.Core.Tests/Rooms/TurnActsTests.cs` (new);
  - `tests/Meshstead.Web.Tests/Api/ActedTurnTests.cs` (new, `[Collection("meshstead")]`);
  - `TurnStateTests.cs` (old-row and unknown-member pins);
  - `HubTests.cs` (`Events` gains `"turnEnded"`);
  - `web/tests/chatStore.spec.ts`, `FailedTurn.spec.ts`.

**Interfaces.**
- The fields and `TurnActs` exactly as in "Stored facts".
  - `RequestedCall.Changes` is set inside `DecideWithCallsAsync`'s write: `stored[i] with { Changes = refusals[i] is null && tools[call.Tool].Effect != ToolEffect.Read }`.
- `TurnTraces`. Each is posted as the agent's message, `InReplyTo` the trigger, with the visibility of a reply (`TurnOutputs.For`, as `DecideNextHandler.cs:321-327`):
  - `MadeChanges = "I made changes for this message and have nothing to add."` (stayed quiet; `Changed`)
  - `ActedQuietly = "I used what was approved for this message and have nothing to add."` (stayed quiet; acted, not `Changed`)
  - `SentAwayAfterChanges = "I was sent away, so I stopped. I had already made changes for this message."` (dismissed; `Changed`)
  - `SentAwayAfterActing = "I was sent away, so I stopped."` (dismissed; acted, not `Changed`)
- `ITurnNotifier.TurnEnded(TurnContext ctx)`, sent as the hub event `turnEnded { turnId, threadId }` to the room's present members. It only clears a bubble. The client's `onTurnEnded` drops the bubble and the turn's started and finished calls, and does **not** reload checkpoints.
- `turnFailed` gains `everyone: bool`, the value the server decided. The client's `onTurnFailed`, for a turn with **no bubble**, still shows the failure when `everyone` is true and still drops it when false (plan should 3). An acted Optional turn that never parked has no bubble.
- `InterruptedTurn(Guid TurnId, string? Agent, TurnMode? Mode, bool Acted)`. **`Acted` is a required parameter** (M3), so the compiler finds every site:
  - `ThreadClaim.cs:110` and `:202`, and `CheckTurnHandler.cs:63`;
  - each fills it with `record is not null && TurnActs.MayHaveActed(record)`.

**Behaviour (each line is guarded).**
1. `TurnWriter.Settled` also returns `TurnPassed` turns. This is defence in depth; the comment explains it is a no-op load for a turn that only read.
2. **`DecideNextHandler`'s final write, for an Optional turn**, with `r = w.Record` under the lock:
   - Nothing to post:
     - `r.Changed`: post `MadeChanges`, then `TurnCompleted`;
     - `r.Acted` only: post `ActedQuietly`, then `TurnCompleted`;
     - otherwise `TurnPassed`, as today.

     Unposted text is never posted.
   - A reply when `!Engaged`:
     - `r.Acted` and `Dismissed`: post `SentAwayAfterChanges` or `SentAwayAfterActing` in place of the reply, then `TurnCompleted`;
     - `r.Acted`, not dismissed (an idle or drift lapse, M1): **post the reply**, as if engaged;
     - unacted: `TurnPassed`, with reason `Dismissed ? "sent-away" : "not-engaged"`.
3. **Step limit.** `atLimit && (!optional || acted) && reply is null` fails the turn, as for Required.
4. **Failure audience.**
   - `TurnActs.TellsEveryone(record)` at `DecideNextHandler.cs:89` and `:426`, `ApprovalHandlers.cs:524` and `CompactThreadHandler.cs:217`.
   - `InterruptedAsync` uses `turn.Mode == TurnMode.Required || turn.Acted`; an unknown mode stays admins-only.
5. **Bubble.**
   - `ResumeTurnHandler` sends `TurnStarted` only when `!IsOptional(record) || record.Acted`.
   - Every end of an Optional turn that posts nothing, and does not tell everyone of a failure, sends `TurnEnded`. That is: a pass (any reason), and a failure told to admins only.
   - An acted Optional post sends `TurnCompleted` as a Required turn does (`if (!optional || acted)` at `:375`), so the client reloads checkpoints and the undo card appears.

- [ ] **Step 1: Write the failing tests.**

  Seed an acted Optional turn by appending its events (as `ApprovalTests.cs:663-671`):
  - `TurnStarted(…, TurnMode.Optional, now)`;
  - `TurnStepDecided(step 1, [new RequestedCall("w1", "write_tool", "{}", Changes: true)])`;
  - `ToolCallCompleted(Succeeded)`.

  Then run `InvokeMessageAndWaitAsync(new DecideNext(thread, turn, 2))` with a scripted model. The room is G (Jeff and Amanda), with jules engaged by "@jules hi". For "acted, not changed", seed a `web_fetch` call (`Changes: false`) with `ApprovalRequested` and `ApprovalDecided(Granted)` instead.

  - **Core `TurnActsTests`**, or `ActedTurnTests` by appended events if `Evolve` cannot be driven directly (S6):
    - `a_grant_of_any_kind_makes_the_turn_acted_but_not_changed`: theory over `once`, `turn`, `always`, `turn-allowance`, `standing-rule`;
    - `a_changing_call_that_ran_makes_the_turn_acted_and_changed`: `Succeeded` and `Failed` set both; `Denied` and `Refused` set neither; a `Changes: false` call that succeeded sets neither;
    - `claims_on_changed_or_an_open_changing_call_and_not_on_a_granted_read`;
    - `quiet_endable_only_when_nothing_else_runs`;
    - `tells_everyone_when_required_or_acted`;
    - `may_have_acted_while_a_changing_call_runs`;
    - `stops_for`: a theory with rows {acted, unacted, required} × {engaged, drifted, dismissed}. It covers the M1 table, including an acted drifted turn giving null and an unacted drifted turn giving "not-engaged";
    - `the_acted_calls_say_which_tool_target_and_outcome`:
      - a carded `danger_tool` call granted, then `Succeeded`, gives one entry `(1, "c1", "danger_tool", "person:{id}", "succeeded", true)`, not two;
      - a granted `web_fetch` gives `(…, "granted", false)` and then `"succeeded"`;
      - a cardless `write_tool` that `Failed` gives `(…, null, "failed", true)`;
      - a denied, refused or `Changes: false`-unasked call adds nothing.
  - `a_turn_that_changed_things_and_stays_quiet_leaves_a_line_and_is_settled` (test 5a). The model calls `stay_quiet` **with unposted text beside it** ("UNPOSTED-MARKER"). Assert:
    - exactly one new agent message, text `TurnTraces.MadeChanges`;
    - no message holds "UNPOSTED-MARKER";
    - `TurnCompleted`;
    - `Tracked.Sent.MessagesOf<SettleCheckpoint>()` holds the turn;
    - the hub receives `turnCompleted`.
  - `a_turn_whose_only_act_was_an_approved_read_says_so_and_not_that_it_changed_things` (M2). The same, with the grant-only seed: the text is `TurnTraces.ActedQuietly`.
  - `a_turn_that_changed_things_and_is_sent_away_while_thinking_leaves_the_line` (test 5b). Hold the model call (`BlockNextCall`), send jules away, release with a reply. The posted text is `SentAwayAfterChanges`, not the reply, then `TurnCompleted` and the settle.
  - `an_acted_turn_whose_listening_lapsed_by_drift_posts_its_reply` (M1). Hold the model call. Disengage by drift: post 15 people's messages, with `EngagementSettings.DriftMessages` lowered to 1 to keep it short, then one more post. Release with a reply: the reply is posted and `TurnCompleted` follows.
  - `an_acted_turn_at_the_step_limit_without_an_answer_fails_for_everyone` (test 5c, 6). With `MaxSteps = 1`: `TurnFailed` "step limit: …", and a non-admin hub client receives `turnFailed` with `everyone: true`.
  - `a_turn_that_only_read_and_stays_quiet_passes_unseen` (test 5d, control): `TurnPassed`, no message; `turnEnded` and no `turnStarted` on the hub.
  - Theory `an_acted_optional_failure_tells_everyone_and_an_unacted_one_tells_admins` (test 6). The six sites, each with an acted and an unacted row:
    - provider failure (`:426`);
    - cannot-run (`:89`: the speaker leaves);
    - resume cannot-run (`ApprovalHandlers.cs:524`);
    - compaction failure (`CompactThreadHandler.cs:217`);
    - interrupted at claim (`ThreadClaim`);
    - **the watchdog (`CheckTurnHandler`)**: a turn past its lease with a `Changes` call open and not waiting. This row is acted by `MayHaveActed`, with `Acted == false` in the record.
  - `the_bubble_comes_back_on_resume_only_for_an_acted_turn_and_every_quiet_end_clears_it` (test 7):
    - an acted parked Optional turn resumed gives `turnStarted`; an unacted one does not;
    - a pass gives `turnEnded`;
    - an admins-only failure gives `turnEnded` to the non-admin;
    - a post clears via `messagePosted`.
  - `old_rows_read_as_not_acted_and_not_changed`. Strip `Acted`, `Changed` and `ActedCalls` from `mt_doc_turnrecord.data`, and `Changes` and `Target` from each `OpenCalls` element (`#-` paths, `QueueSqlCommand`, as `6b91dd6`). The record loads with defaults, and the turn runs to completion. The event pin: serialize a `TurnStepDecided` with `store.Options.Serializer()`, remove `Changes` from the JSON, deserialize, and `Changes == false`.
  - `a_newer_build_s_unknown_fields_do_not_break_a_read` (plan should 4, the rollback half of S3). Add `"FutureField": 1` to a stored `TurnStepDecided` event's JSON and to a `TurnRecord` document. Both deserialize with the store's serializer, with every known field intact.
  - `a_required_turn_ends_as_before` (control): reply posted as today; failure to everyone; no `turnEnded`.
  - Vitest:
    - `turnEnded_removes_the_bubble_and_does_not_reload_checkpoints`;
    - `an_everyone_failure_without_a_bubble_is_shown`;
    - `an_admins_only_failure_without_a_bubble_is_not`.
- [ ] **Step 2: Run** `--filter-class "*ActedTurnTests*"`, Core and Vitest. Expected: FAIL.
- [ ] **Step 3: Implement.** Make the codegen baseline first.
- [ ] **Step 4: Run.** Then `*OptionalTurnTests*`, `*ParkedTurnTests*`, `*HubTests*`, `*TurnStateTests*`, `*StepTurnTests*`, `*TurnClaimTests*`. **Mutations (full):**
  - **Facts:**
    - `Acted` never set: 5a, 5b, 5c and 6 go red;
    - `Acted` set for a `Changes: false` unasked call: 5d goes red;
    - `Acted` set on `Denied`: the Core row goes red;
    - a grant does not set `Acted`: the Core theory goes red;
    - **`Changed` set by a grant**: the M2 approved-read test and the Core `claims_…` row go red;
    - `Changes` set for a refused call: the Core refused row goes red;
    - the projection reads the open call after `RemoveAll`: the `ActedCalls` test goes red (no tool).
  - **`ActedCalls`:**
    - not updated on completion: red;
    - added twice: red;
    - the target not copied: red.
  - **Ends:**
    - the trace replaced by `TurnPassed`: 5a goes red;
    - the trace replaced by the unposted text: 5a goes red;
    - `MadeChanges` used for a grant-only turn: the M2 test goes red;
    - the reply posted when dismissed: 5b goes red;
    - **the acted reply dropped on a drift lapse** (keyed on `Engaged`): the M1 test goes red;
    - the step-limit condition left at `!optional`: 5c goes red.
  - **Notices:**
    - each of the six sites keyed on Mode alone: that site's acted row goes red (name each);
    - `CheckTurnHandler` passing `Acted: false`: the watchdog row goes red;
    - `MayHaveActed` reduced to `Acted`: the watchdog row goes red;
    - `TurnCompleted` not sent on an acted post: 5a's `turnCompleted` assertion goes red.
  - **Bubble:**
    - resume bubble unconditional: the unacted row of 7 goes red;
    - `TurnEnded` not sent on a pass, or on an admins-only failure: 7 goes red;
    - the client dropping an everyone-failure without a bubble: the Vitest goes red.
  - **Settle:** `Settled` left as it was: the pure test `settled_includes_a_passed_turn` goes red (D5).
- [ ] **Step 5:** Run the full Web suite, Core and `npm test`. Codegen diff empty. Commit: `feat(turns): a turn that has acted is always settled, seen and announced`.

### Task 4 [Opus]: Engagement is re-checked where a step's calls are sent (must 1, step write; M1)

**Files:** `DecideNextHandler.cs` (`DecideWithCallsAsync` gains `optional`; it is private). Tests go in `tests/Meshstead.Web.Tests/Api/ListeningTests.cs`.

**Behaviour.** Inside the write, before anything is sent, evaluate `optional ? TurnActs.StopsFor(w.Record!, w.Stream.Aggregate!) : null`. When it gives `(reason, words)`:
- append the `TurnStepDecided` with every call, all with `Changes: false`;
- complete each call `Refused` with `words`;
- send no `ExecuteTool` and no `DecideNext`;
- end the turn:
  - unacted: `TurnPassed(reason)`, then notify `TurnEnded`;
  - acted: this can only be "sent-away" (M1). Post `SentAwayAfterChanges` or `SentAwayAfterActing`, then `TurnCompleted`, then notify `MessagePosted` and `TurnCompleted`.

New constants in `Approvals`, reused by Tasks 5 and 6:
- `SentAway = "You were sent away, so this was not run."`
- `NotEngaged = "You are no longer following this conversation, so this was not run."`

- [ ] **Tests.** Jeff and Amanda in G, jules engaged, Amanda's message untagged, with steps 1 and 2 scripted as `echo_tool`.
  - `sent_away_between_steps_sends_no_more_calls_and_ends` (test 2). Hold step 2's model call, send jules away, release. Assert:
    - `Tools.Echo.Runs == 1`;
    - step 2's call is `Refused` with `Approvals.SentAway`;
    - `TurnPassed("sent-away")`;
    - `Tracked.Sent` holds no `DecideNext` for step 3;
    - `turnEnded`.
  - `an_unacted_turn_whose_listening_lapsed_between_steps_ends_not_engaged` (M1). Same, but the lapse is a drift (`DriftMessages = 1`, two posts by Jeff). The call is refused with `Approvals.NotEngaged` (the literal is pinned), and the turn ends with `TurnPassed("not-engaged")`. Neither the tool result nor the `TurnPassed` reason contains "sent away".
  - `an_acted_turn_whose_listening_lapsed_between_steps_carries_on` (M1). The acted seed, then a drift during the hold: step 2's call is sent (`Echo.Runs` increments), and the turn replies.
  - `an_acted_turn_sent_away_between_steps_leaves_the_line_and_settles` (test 2, acted): `SentAwayAfterChanges`, `TurnCompleted`, `SettleCheckpoint`.
  - `sent_away_while_the_step_waits_for_the_lock_is_seen` (I1 shape). A holder session takes the lock, the step's commit waits (`UntilWaitingOnLockAsync`), the holder appends `AgentDisengaged(Dismissed)` and commits, and the step ends "sent-away".
  - `idle_or_drift_ended_at_the_post_gives_no_turn` (test 3, second half; a pin of today's behaviour).
  - `not_engaged_at_start_is_skipped` (test 4). Cite the existing pin by name if one exists; otherwise add it.
  - `a_named_turn_whose_agent_is_sent_away_keeps_working` (Required control).
- [ ] **Mutations (full):**
  - the check removed: test 2 goes red;
  - the check read before the lock (from the loaded thread): the I1 test goes red;
  - the acted rule keyed on `Engaged` instead of `Dismissed`: the acted drift row goes red;
  - the unacted rule keyed on `Dismissed` only: the unacted drift row goes red (its call runs);
  - the reason or words "sent-away" used for a drift: the unacted drift row goes red;
  - applied to Required: the control goes red;
  - `TurnPassed` used for an acted turn: the acted row goes red.
- [ ] Codegen diff empty. Run the full Web suite. Commit: `feat(turns): an agent sent away stops at its next step; a lapse stops only a turn that has done nothing`.

### Task 5 [Opus]: An Optional turn's approvals go to the speaker, short and quiet before acting

**Why.** Musts 1 (approval half), 5 and 7, and shoulds 1 and 3. The offering stays Read-only, so this is v2 for reads, which is safe on its own.

**Files:** `ApprovalHandlers.cs`.
- New tests: `tests/Meshstead.Web.Tests/Authority/OptionalApprovalTests.cs`.
- Rewrite the four pinned tests.

**Behaviour.**
1. **The refusal chain** (`ToolApprovalNeededHandler`, replacing `:351`). Let `optional = TurnActs.IsOptional(record)` and `acted = record.Acted`, both read under the lock.
   - **First:**
     - `optional ? TurnActs.StopsFor(record, thread) : null` gives `(reason, words)` → **end the call** with it (M1);
     - `optional && !acted && thread.LastQueued.TryGetValue(record.Agent, out var newest) && newest != record.TriggerMessageId` → end with `("superseded", Approvals.Superseded = "A newer message came in, so this was not run.")`.
   - Then today's chain, unchanged: cannot, archived, gone, speaker left, someone else's.
   - Then the cover lookup, unchanged.
   - Then, **after the covers** (plan should 2): `optional && !acted && record.OpenCalls.Any(o => o.CallId != msg.CallId && o.AwaitingApproval)` → **refuse this call only**. Give it a denied result with `Approvals.OneAsk = "Only one approval can wait at a time on a message that didn't name you. Wait for the answer to the one already asked."`, then `MoveOnAsync`. The turn parks on its first card. After a grant it has acted and may ask again.
   - "End the call" means: when `TurnActs.QuietEndable(record, msg.CallId)` holds, a quiet end (below) with no card; otherwise today's refusal (a denied result, then `MoveOnAsync`).
2. **Card life.** `Asked(...)` uses `optional && !acted ? settings.OptionalApprovalLifetime : settings.ApprovalLifetime`, decided when the card is asked (D8).
3. **Quiet end:** `Approvals.QuietEndAsync(TurnWrite w, ConversationThread thread, TurnRecord record, OrgSnapshot org, int step, string callId, bool hadCard, ApprovalDecision decision, DateTimeOffset now)`. It returns the other cards it resolved, and appends:
   - `ApprovalDecided(declined, decision.By, …, decision.Reason)` for this call, only when `hadCard`;
   - this call's `DeclinedResult`;
   - for every other open call (each one awaits a card, by `QuietEndable`): `ApprovalDecided(declined, null, reason)` and its `DeclinedResult`;
   - `TurnPassed(record.Id, decision.Reason)`.

   It does not call `MoveOnAsync`.
4. **`DecideAsync`'s decline branch** (`:178-185`): a quiet end when `TurnActs.QuietEndable(record, callId)` holds; otherwise as today.
5. **Announcement.** `ApprovalOutcome` gains `IReadOnlyList<PendingApproval> AlsoResolved` (default `[]`) and `bool Ended`. `AnnounceAsync` sends `ApprovalResolved` and `ToolFinished(Denied)` for each card, then `TurnEnded` when `Ended`. `ToolApprovalNeededHandler` announces its quiet ends the same way. A call that never had a card gets only `ToolFinished`.
6. **Covers:** no code. They now apply to an Optional turn, behind the `StopsFor` check (must 7, ruling 3).
7. **Remove `Approvals.OptionalTurn`** and its doc-comment sentence (`:296`) (should 3).

- [ ] **Tests** (`OptionalApprovalTests`). Setup: jules `provider: "fake"`, with `web_fetch` set up for composed addresses (as in `WebFetchProvenanceTests`); Jeff and Amanda in G; "@jules hi"; then Amanda posts untagged.
  - `a_listeners_card_goes_to_the_speaker_with_the_short_life` (9a, 15). Assert:
    - `Owner == Amanda`;
    - `ExpiresAt - At == Settings.OptionalApprovalLifetime`;
    - the scheduled envelope's `ScheduledTime == ExpiresAt`;
    - Jeff sees the card with `CanApprove == false`, and Amanda with `true`.
  - Theory `an_unapproved_card_before_acting_ends_the_turn_quietly` (9b). Rows: deny; expire (back-dated, then `ExpireApproval`); Amanda leaves; the room is archived. Each row asserts:
    - one `ApprovalDecided` with the row's reason;
    - the denied `ToolCallCompleted`;
    - `TurnPassed(reason)`;
    - no agent message, and no `DecideNext` in `Tracked.Sent`;
    - `approvalResolved` and `turnEnded` on the hub.
  - `a_second_ask_before_acting_is_refused_and_the_turn_waits_on_the_first` (should 1, as revised). Two composed fetches in one step:
    - exactly one `ApprovalRequested` (c1), one `approvalRequested` on the hub, and no `ApprovalDecided`;
    - c2 has a denied `ToolCallCompleted` with `Approvals.OneAsk` (literal pinned);
    - the turn is `AwaitingApproval`;
    - after Amanda grants c1, it resumes.
  - `a_second_call_a_standing_rule_covers_is_not_a_second_ask` (should 2, cover order). Make a standing rule for c2's target first. c2 runs by the rule, with no `OneAsk`.
  - `a_card_after_acting_has_the_normal_life_and_a_deny_lets_the_turn_go_on` (10). The acted seed, then `ToolApprovalNeeded` for a seeded `danger_tool` call. Its life is `ApprovalLifetime`; a deny is followed by the next `DecideNext` and the model's reply.
  - `sent_away_before_the_approval_is_asked_gets_no_card` (3). Hold the run with `Write.BeforeApprovalCheck`, or seed the `ToolApprovalNeeded` after a send-away. Say in the report which one reaches the path. Assert: no `ApprovalRequested`, and `TurnPassed("sent-away")`.
  - `an_unacted_turn_whose_listening_lapsed_before_the_ask_ends_not_engaged` (M1): `TurnPassed("not-engaged")`, with `Approvals.NotEngaged`.
  - `an_acted_turn_whose_listening_lapsed_still_gets_its_card` (M1): the acted seed with a drift lapse, and the card is asked with the normal life.
  - `superseded_while_running_gets_no_card` (12, ask time). Plus `an_acted_turn_is_not_superseded_at_ask`.
  - `approving_after_expiry_but_before_the_timer_is_refused` (13). The short card is back-dated: 409, nothing written, no fetch.
  - `a_late_timer_on_a_turn_that_ended_quietly_writes_nothing` (S2).
  - `a_deny_while_another_call_runs_lets_the_turn_go_on`. Hold a sibling `HeldTool` call. A deny gives the denied result, no `TurnPassed`, and after the release the model is called.
  - Theory `still_refused_as_before_on_a_listening_turn` (16), with rows someone else's target and an archived room.
  - **The rewrites** (must 7, test 11), each with a sent-away counterpart that runs nothing:
    - `an_optional_turn_never_asks_for_approval` → `an_engaged_listener_asks_its_speaker_and_a_sent_away_one_asks_nobody` (pins the literal `"You were sent away, so this was not run."`);
    - `a_listening_turn_gets_no_allowance` → `an_engaged_listener_uses_its_turn_allowance_and_a_sent_away_one_does_not`;
    - `a_rule_never_approves_on_a_listening_turn` → `a_standing_rule_covers_an_engaged_listener_and_not_one_sent_away`;
    - `a_listening_turn_cannot_fetch_a_composed_address` → `an_engaged_listener_fetches_a_composed_address_once_approved`.
  - `a_required_turns_cards_are_unchanged` (control).
- [ ] **Mutations (full):**
  - **Engagement and supersede:**
    - `StopsFor` removed from the approval handler: test 3 goes red;
    - `StopsFor` moved after the covers: the standing-rule rewrite goes red;
    - the acted rule keyed on `Engaged`: the acted-drift row goes red;
    - the ask-time supersede removed: 12 goes red;
    - its `!acted` clause removed: `an_acted_turn_is_not_superseded_at_ask` goes red.
  - **One ask:**
    - the check removed: the one-ask test goes red (two cards);
    - it ends the turn instead of refusing the call: the one-ask test goes red;
    - it is placed before the covers: the standing-rule one-ask test goes red.
  - **Life:**
    - the short life used after acting: 10 goes red;
    - the normal life used before acting: 9a goes red.
  - **Quiet end:**
    - replaced by `MoveOnAsync`: each 9b row goes red;
    - applied after acting: 10 goes red;
    - the denied result omitted: 9b goes red;
    - `QuietEndable` without its "others all waiting" clause: the sibling test goes red;
    - other cards not announced: a 9b row seeded with a second card (from `ApprovalRequested` appended) goes red.
  - **Kept checks:**
    - the endpoint's expiry check removed (`ApprovalDecisions.cs:51`): 13 goes red;
    - a kept refusal moved after the card: 16 goes red;
    - the null-mode read flipped: the Core `TurnActs` row goes red.
- [ ] Codegen diff empty. Run the full Web suite and Core. Commit: `feat(approvals): an engaged listener asks its speaker; before it has acted the card is short and a no ends it quietly`.

### Task 6 [Opus]: A newer message withdraws an unacted card; Send away withdraws every card; a grant for a dismissed agent declines

**Why.** Must 4, should 2, and rulings M1 and M4.

**Files:**
- `PostMessage.cs`;
- `SendAway.cs` (**signature change: codegen**);
- `ApprovalHandlers.cs`: `ExpireApprovalHandler`, and `DecideAsync`'s grant branch.
- Tests: `tests/Meshstead.Web.Tests/Authority/SupersedeApprovalTests.cs` (new) and `ListeningTests.cs`.

**Behaviour.**
- **`PostMessage.Post`:** for each planned turn, cascade `ExpireApproval(threadId, p.TurnId, p.CallId, Approvals.SupersededReason)` for every `p` in the locked `thread.PendingApprovals.Values` with `p.Agent == turn.Agent`. The handler decides.
- **`SendAwayEndpoint.Post`** returns `(IResult, OutgoingMessages)`:
  - `EngagementChanged`, plus `ExpireApproval(…, Approvals.SentAwayReason)` for **each of that agent's pending approvals**, acted or not (M4);
  - its early returns become `[]`;
  - lock-after-gate and `[NotBody] Person caller` stay.
- **`ExpireApprovalHandler` verdict**, after owner-left and room-archived, before the expiry check:
  - `Superseded` when `IsOptional(r) && !r.Acted && LastQueued[r.Agent] != r.TriggerMessageId` → decline `(null, "superseded", Approvals.Superseded)`;
  - `SentAway` when `IsOptional(r) && thread.Dismissed.Contains(r.Agent)` → decline `(null, "sent-away", Approvals.SentAway)`. It is keyed on `Dismissed`, not on `Engaged` (M1). For an unacted turn, Task 5's quiet end applies. For an acted turn, the normal move-on applies: a denied result, then resume, then the next step's `StopsFor` ends it with the trace (Tasks 3 and 4). That is the settle and the "I was sent away" line at once.
- **`DecideAsync`'s grant branch** (M4). After the unchecked conversion (`:135`): `decision.Granted && IsOptional(record) && thread.Dismissed.Contains(record.Agent)` becomes `ApprovalDecision.Decline(decision.By, Approvals.SentAwayReason, Approvals.SentAway)`, so the call never runs.
- The doc comments say that **any person's message that queues a turn for the agent supersedes**.

- [ ] **Tests** (12; should 2; M1; M4):
  - `a_newer_message_withdraws_an_unacted_card_and_ends_the_turn_quietly`;
  - `a_message_from_someone_else_also_withdraws_it`;
  - `an_acted_turns_card_survives_a_newer_message`;
  - `a_message_that_gives_the_agent_no_turn_leaves_the_card`. Rows: a message naming Jeff, and one naming sage. Assert `Tracked.Sent.MessagesOf<ExpireApproval>()` is empty, and the card is pending.
  - `a_post_withdraws_only_that_agent_s_cards`. jules and sage each have a pending card; a message queues only jules. `Tracked.Sent.MessagesOf<ExpireApproval>()` is exactly `[jules's card]`, asserted on what was sent (M5).
  - `a_post_whose_commit_fails_sends_no_withdrawal` (note 45). Arm `f.CommitFailure` on the post's append: neither `ExpireApproval` nor `RunTurn` is in `Tracked.Sent`/`Scheduled`.
  - Theory `a_withdrawal_that_does_not_apply_changes_nothing`. Rows:
    - `"superseded"` for a Required card;
    - `"superseded"` for an Optional card whose trigger is still newest;
    - `"sent-away"` while the agent is engaged;
    - `"sent-away"` when it lapsed by drift but was not dismissed (M1).

    Each row writes no event.
  - `a_grant_and_a_withdrawal_together_decide_once` (I1: hold the lock, queue both, release). Exactly one `ApprovalDecided`, and the fetch runs at most once, consistently with it.
  - `send_away_withdraws_an_unacted_card` (should 2): `ApprovalDecided("sent-away")`, `TurnPassed("sent-away")`.
  - **`send_away_ends_an_acted_turn_parked_on_a_card`** (M4; replaces the old `send_away_leaves_an_acted_turns_card`). An acted parked Optional turn with a `danger_tool` card is sent away. Assert, in order:
    - `ApprovalDecided("sent-away")`;
    - the denied result;
    - `ResumeTurn`;
    - the next step ends with `SentAwayAfterChanges`;
    - `TurnCompleted` and `SettleCheckpoint`;
    - `Tools.Danger.Runs == 0`.
  - `a_grant_for_a_dismissed_agent_is_a_decline` (M4). Send away commits; the grant is pressed before the cascade lands. To build that ordering: a held lock, with the `ExpireApproval` not yet played. Assert: `ApprovalDecided(Granted: false, Reason: "sent-away")`, and the tool did not run.
  - `send_away_withdraws_only_that_agent_s_cards`: `Tracked.Sent` is exactly that agent's cards (M5).
  - `a_send_away_whose_commit_fails_sends_nothing` (note 45): neither `EngagementChanged` nor `ExpireApproval` is sent.
  - `a_required_card_survives_a_newer_message_and_send_away` (control). Note: Send away cascades for a Required card too, but the handler leaves it.
- [ ] **Implement.** Make the codegen baseline first. Then run codegen (exit 0), diff, and **read** the generated SendAway file: quote the outbox cascade and confirm it goes after commit (S4).
- [ ] **Mutations (full):**
  - **Supersede:**
    - without the acted check: `an_acted_turns_card_survives…` goes red;
    - without the Optional check: the Required row goes red;
    - without the `LastQueued` check: the still-newest row goes red;
    - the cascade sent for every agent's cards: `a_post_withdraws_only_that_agent_s_cards` goes red (on `Tracked.Sent`);
    - the cascade sent outside the transaction (on `IMessageBus`): the post commit-failure test goes red.
  - **Send away:**
    - the rule keyed on `!Engaged`: the drift row goes red;
    - the rule with an `!acted` clause: `send_away_ends_an_acted_turn…` goes red;
    - the cascade only for unacted turns: the same test goes red;
    - the cascade for every agent: `send_away_withdraws_only…` goes red;
    - the cascade outside the transaction: the SendAway commit-failure test goes red.
  - **Grant:** the conversion removed: `a_grant_for_a_dismissed_agent_is_a_decline` goes red (the tool runs).
- [ ] Run the full Web suite, including `WireSurfaceTests` (the 204 is unchanged) and `GateLoaderTests`. Commit: `feat(approvals): a newer message withdraws an unacted card; Send away withdraws every card and stops the turn`.

### Task 7 [Sonnet]: Say in the prompt that passing means not acting (must 9)

**Files:** `PromptBuilder.cs`, `AgentPlatformPrompt.cs` (through `ListeningExample`). Tests go in Core `PromptBuilderTests` and Web `AgentPlatformPromptTests`.

**Interfaces.**
- `public const string ActingNote = " You can change things on this turn. Change nothing unless this message is for you and you are taking it on, and if you take it on, say so."`
- `Build(..., bool mayChange = false)`. On an Optional turn with `mayChange`, the listening paragraph is `ListeningNote + OwnReplyNote? + NamedNote? + ActingNote`, placed before `OnThisMessage`/`QuietRule`, so the quiet rule stays last.
- `ListeningExample` gains the acting sentence, marked `(when it has tools that change things)` (should 6, its other part).
- `DecideNextHandler` passes `mayChange: optional && offered.Any(t => t.Effect != ToolEffect.Read)`. It is false until Task 9, whose end-to-end test proves the wiring.

- [ ] **Tests:**
  - `an_optional_turn_with_changing_tools_is_told_to_change_nothing_unless_it_takes_the_message` (20);
  - `without_changing_tools_or_on_a_required_turn_the_sentence_is_absent` (20);
  - `the_quiet_rule_is_still_last` (20);
  - the `ListeningExample` pin (`ShouldBe`).
- [ ] Sampled mutation: the sentence added on Required; the absent row goes red. Codegen diff empty. Commit: `feat(turns): a listener that can change things is told to change nothing unless it takes the message`.

### Task 8 [Sonnet]: The card says the agent was not named, and shows its expiry (must 8)

**Files.**
- Server:
  - `TurnStepEvents.cs` (`ApprovalRequested.Unnamed`);
  - `ConversationThread.cs` (`PendingApproval.Unnamed`, `From`);
  - `ApprovalHandlers.cs` (`Asked` sets `Unnamed: TurnActs.IsOptional(record) && !record.NamedPlainly`);
  - `ApprovalView.cs` (trailing `bool Unnamed`);
  - `HubTurnNotifier.cs` (`unnamed`).
- Client: `types.ts`, `ApprovalCard.vue`, `store.ts`, and every place `ApprovalCard` renders (grep; this includes `ApprovalsPage` if it uses the card).
- Tests: `OptionalApprovalTests.cs` (server rows), `TurnStateTests.cs`, `web/tests/ApprovalCard.spec.ts`, `chatStore.spec.ts`.

**Copy (exact).**
- `unnamed`, shown to the owner: `{agentName} is following your message; you didn't name it.`
- `unnamed`, shown to others: `{agentName} is following {ownerName}'s message; it wasn't named.`
- With under 120 s left: `Expires in {n} s`, counted from the store's `now` tick, as the listening chips do (`store.ts:145`).
- At zero: every button is disabled and the card says `Expired`.
- On `approvalResolved`, the card is replaced for this session by a line:
  - `{agentName}'s request to use {tool} expired.` when the reason is `expired`;
  - `{agentName}'s request to use {tool} was withdrawn.` when it is `superseded` or `sent-away`.

  Any other reason removes the card as today. The lines do not survive a reload, which is accepted.

- [ ] **Tests:**
  - server:
    - `a_listeners_card_is_marked_unnamed_and_a_named_or_plainly_named_one_is_not` (GET and hub);
    - `a_pending_approval_stored_before_unnamed_existed_reads_false` (the `6b91dd6` pattern on the snapshot's `PendingApprovals` entry);
    - an exact-names pin of the approval view's JSON;
  - Vitest:
    - `an_unnamed_card_says_so_to_its_owner_and_to_others`;
    - `a_short_card_counts_down_and_disables_at_zero` (fake timers);
    - `a_card_that_expired_leaves_a_line`;
    - `a_withdrawn_card_leaves_a_line`;
    - `a_long_card_shows_no_countdown`.
- [ ] **Mutations:**
  - full, on the stored field:
    - `Unnamed` set from Mode alone: the plainly-named row goes red;
    - the old-row default flipped: the pin goes red;
  - sampled, on the client: the zero check off by one; the owner wording shown to everyone.
- [ ] Codegen diff empty: `ApprovalView`'s shape is not in the generated code; confirm and say so. Commit: `feat(web): a card from an agent you didn't name says so, and a short card counts down`.

### Task 9 [Opus]: Engaged agents get every tool, one agent acts per message, and the work shows

**Why.** Must 3, the rest of must 6, and required tests 1, 7 (acting), 8 and 14. The offering ships **with** the guard (D1).

**Files:** `TurnLoader.cs` (`LoadedTurn.AnotherClaims`, init), `DecideNextHandler.cs`. Tests go in `tests/Meshstead.Web.Tests/Api/EngagedWorkTests.cs` (new), plus the classes that pin Read-only offering (grep `OfferedTools`).

**Behaviour.**
1. `TurnLoader` (`:95-98`): `AnotherClaims = records.Any(TurnActs.Claims)`, with `Claims` keyed on `Changed` (M2).
2. **Offering** (`:110-112`):
   - `atLimit`: nothing;
   - `optional && loaded.AnotherClaims`: Read only;
   - otherwise `agentTools`.
3. **The one-writer guard under the lock** (`DecideWithCallsAsync`'s write). For an Optional turn with mates:
   - load the mates' records for this trigger (`w.Outbox.Session!.LoadManyAsync<TurnRecord>(ct, ids)`, with ids `TurnIds.ForTrigger(trigger, mate)` for each `loaded.RoomAgents`), keeping this thread and this trigger;
   - if any `Claims`, refuse every call to one of the agent's own non-Read tools with `DecideNextHandler.OneWriter = "Another agent is already working on this message, so this was not run. You can read and reply; the person can mention you with @ to have you do it."`, before the offered-tool clause.
4. **Bubble when it acts.** After the commit, when an Optional turn sent a call with `Changes`, notify `TurnStarted(ctx)` before the `ToolStarted` notices.
5. `AskOptionalAsync`'s doc comment: calls to run are the agent's tools, not only read-only ones.

- [ ] **Tests** (`EngagedWorkTests`). Setup: Jeff and Amanda in G; jules and sage `provider: "fake"`, each with `write_tool`, `danger_tool`, `echo_tool` and `web_fetch` (composed addresses); both engaged.
  - `an_engaged_listener_runs_a_changing_tool_on_an_untagged_message_and_replies` (1). Amanda posts "also handle the empty cart". Assert:
    - `write_tool` is offered;
    - `Write.Runs == 1`;
    - the reply is posted, then `TurnCompleted`, `SettleCheckpoint`, and `Acted && Changed`;
    - the tail contains `PromptBuilder.ActingNote`.
  - Theory `the_same_message_naming_a_person_or_another_agent_gives_no_turn` (1).
  - `the_bubble_appears_when_a_listener_starts_changing_things_and_clears_at_the_end` (7).
  - Theory `the_second_agent_on_a_message_can_only_read_and_speak` (8). Each row states jules's state and what sage then gets:
    - jules is parked on a `danger_tool` card: sage is offered Read only, and its `write_tool` call is refused with `OneWriter`;
    - jules completed after a write: the same;
    - jules passed without acting: sage writes;
    - **jules's `web_fetch` card was granted (acted, not changed): sage writes** (M2);
    - jules replied without acting: sage writes (D3).
  - `a_reader_granted_later_does_not_stop_the_writer` (M2). Sage writes first, then jules's earlier fetch card is granted, then sage's next step's `write_tool` runs.
  - `a_change_that_appears_during_the_second_agents_model_call_is_refused_under_the_lock` (8, race). With M2's predicate, real traffic cannot make another turn claim while this one holds the thread, so the race is **built by appending events directly** (as D5 does for `Settled`). Steps:
    1. Hold sage's model call (`BlockNextCall`).
    2. Append to the thread a `TurnStepDecided` with a `Changes: true` call and its `ToolCallCompleted(Succeeded)` for jules's turn on the same trigger.
    3. Release with a `write_tool` call.

    Assert: it is refused with `OneWriter` (literal pinned), and `Write.Runs == 0`.
  - Theory `a_guest_speaker_gets_what_the_same_message_with_at_would_get` (14). Compare the two runs field by field: the workspace refusal, the card's guest visibility, and admin approval.
  - `two_named_agents_both_write_as_before` (Required control).
- [ ] **Mutations (full):**
  - **Offering and guard:**
    - the Read-only filter left in place: 1 goes red;
    - the guard dropped from the offering: the parked row goes red;
    - the guard dropped under the lock: the race test goes red;
    - the guard applied when the other only passed: the passed row goes red;
    - **`Claims` keyed on `Acted`**: the granted-read row and `a_reader_granted_later…` go red (M2);
    - `Claims` keyed on `Completed`: the replied-without-acting row goes red;
    - the guard applied to Required: the control goes red.
  - **Bubble and wiring:**
    - no bubble when acting: 7 goes red;
    - `mayChange` hard-coded false: 1's tail assertion goes red.
- [ ] Codegen diff empty. Run the full Web suite, Core and `npm test`. Commit: `feat(turns): an engaged agent can do the work an untagged follow-up asks for; one agent acts per message`.

### Task 10 [Sonnet]: README and docs

- `README.md`, the shared-room paragraph. It must say:
  - an agent named once keeps working with the group: an untagged follow-up from anyone gets its full tools, and its approvals go to whoever wrote the message;
  - a person's Send away stops it at its next step;
  - if it is idle for 60 min, or after 15 people's messages that don't involve it, it stops listening, but a piece of work it has already started is allowed to finish;
  - on one message, one agent does the work and the other can read and reply; name it with `@` to have it act too;
  - a card on a message that didn't name the agent waits about a minute, and is withdrawn when a newer message comes in.
- `docs/` (the spec's addressing section, if it describes the Read-only limit): one matching paragraph.
- Commit: `docs: engaged agents can work in group rooms`.

---

## VERIFY-BY-SPIKE notes

- **S1. Reading other turns' records under the lock.** `w.Outbox.Session!.LoadManyAsync<TurnRecord>(ct, ids)` inside a `TurnWriter` write: `ThreadClaim.HolderAsync` already loads a `TurnRecord` there. Confirm the overload `TurnLoader.cs:96` uses. Task 9's race is built by appending events, not from traffic (M2).
- **S2. Ending a turn quietly cancels nothing.** The scheduled `ExpireApproval` lands later and meets `DecideAsync`'s `Waiting` guard, so it writes nothing. Do not look for a per-envelope cancel. Pinned in Task 5.
- **S3. Serializer tolerance, both ways.** No serializer is set (`Program.cs:145-200`), so Marten 9.59's default applies.
  - Forward: a missing trailing constructor parameter reads as its default. The precedent is `BudgetSeconds`.
  - Rollback: an unknown member is skipped.

  Both halves are now **tests** in Task 3 (plan should 4).
- **S4. `SendAway` returning `(IResult, OutgoingMessages)`.** `PostMessage` has the same shape with the same exclusive fetch, so this is a confirmation. Read the generated file, or use `dotnet run -- wolverine-diagnostics codegen-preview --route "POST /api/threads/{threadId}/agents/{agentId}/send-away"`.
- **S5. The 60 s timer's latency.** It is cosmetic: the endpoint checks expiry itself (`ApprovalDecisions.cs:51`). Measure it on APPSVR2 (manual step B3).
- **S6. Driving `TurnRecordProjection.Evolve` directly.** If `JasperFx.Events.Event<T>` cannot be constructed with a stream id, Task 3's Core projection rows move to `ActedTurnTests`, driven by appending events.
- **S7. JSON paths for the pins.** Property casing (PascalCase, as `'Dismissed'` in `6b91dd6`), and `#-` into the `OpenCalls` and `PendingApprovals` elements.

## Deploy checklist (each PR)

1. **Stored records.** Only the trailing optional fields in "Stored facts". Old rows read as defaults, and unknown members are tolerated; both are pinned in Tasks 3 and 8. No DDL, index, new type or rebuild.
2. **Rollback safety.** The previous image reads new rows (pinned) and ignores:
   - queued `ExpireApproval("superseded"/"sent-away")` messages: `NotFound`, harmless;
   - the new `TurnPassed` reasons;
   - `turnEnded` and the `everyone` / `unnamed` payload fields: unknown to an old client. Ship client and server together, as one image does.

   **A turn that acted on the new image and then passes after a rollback is not settled by the old code, which settles only completed and failed turns:** that turn shows no undo card. Roll back only when no Optional turn is mid-work, or accept this.
3. **In flight at deploy.** Old Optional turns are Read-only and unacted, and continue. Required turns are unaffected.
4. **Config.** `Meshstead:Approvals:OptionalExpireSeconds` is optional (default 60). Startup names a bad value.
5. **Codegen.** The Dockerfile regenerates. For PR B, confirm `codegen write` exits 0 and the SendAway chain is present.
6. **Cache.** The head is unchanged. `SummaryPrefix` costs one miss on summarised threads.
7. **Backup and rollback routine** on APPSVR2 as usual. The owner deploys.

## Manual script for the owner

The room is "Bill and Scout", with the owner as the only person: `bill` and `scout`, and `scout` has `web_fetch`. For part C, give `bill` a builder role and `scout` a QA role, both with workspace and sandbox tools. Engage both with "@bill @scout hello" first.

**After PR A (Tasks 1 and 1b).**
- A1. "What's the latest php release?" (names nobody). Let it play out; with B, Scout's refusal has the new copy. Then say "Hey guys". Expected: both greet, and neither answers the php question.
- A2. "Any update on that php question?" Expected: one agent picks it up.

**After Task 6.**
- B1. Untagged php question. Expected: Scout's card for you. Approve, and Scout answers.
- B2. Same, then Don't allow. Expected: no "I couldn't" message, and nothing else.
- B3. Same, and let it run out. Expected: no message. Note how many seconds after 60 the server's line came (S5).
- B4. Same, and send another message while the card is up. Expected: the card is withdrawn, and Scout handles the new message.
- B5. Same, and press Send away on Scout while the card is up. Expected: the card is withdrawn and nothing is posted.
- B6. Always allow php.net, then ask again untagged. Expected: no card.
- B7. "@scout …". Expected: today's named behaviour (24 h card, no countdown).

**After Task 8.** Repeat B1 and B3. Expected: "Scout is following your message; you didn't name it.", a countdown, and an "expired" line.

**After Task 9.**
- C1. Untagged: "Build a hello-world page in the workspace." Expected:
  - one agent works: a bubble once it changes things, tool lines, a reply saying what it did, and an undo card;
  - the other does not also write.
- C2. Untagged: "Also add a footer." Expected: the builder continues.
- C3. During a long build, press Send away on the builder; repeat once while it waits on a card. Expected: both times it stops (at its next step, or at once if it was waiting on a card). It posts "I was sent away, so I stopped. I had already made changes for this message.", and the undo card shows its changes.
- C4. "@scout run the tests on it." Expected: Scout runs them.
- C5. Chatter: "lol nice", "brb coffee". Expected: no tool lines, cards or bubbles.
- C6. Give the builder a long task, then send 15 short messages that don't name it. Expected: it finishes its work and replies (M1). Afterwards, an untagged ask to it gets no turn; name it to bring it back.

**What one person cannot verify.** Each item is covered by the named automated tests. With a second account (an invite to an alias, in a private window), 1-5 become checkable.
1. A card owned by a speaker other than the room's owner, which others see but cannot act on (test 15).
2. A colleague's message withdrawing your card (Task 6).
3. An admin approving a room's thing for another member (test 14).
4. The non-speaker wording on an unnamed card (Task 8).
5. The speaker leaving while their card waits (test 9b).
6. A guest's untagged message (test 14).
7. Drift driven by other people's messages (C6 is a one-person stand-in).
8. Two different people's messages on one trigger: this cannot happen, because a message has one speaker.

## Risks

1. **Misjudged chatter.** An engaged agent can still take overheard talk as a request and change something first. What bounds it:
   - engagement lapses for new work;
   - Send away stops it (Tasks 4 and 6);
   - one writer per message (Task 9);
   - a trace and an undo card (Task 3);
   - the acting sentence (Task 7).

   The first misjudged write cannot be prevented. Manual step C5 checks it. Fable's minimum safe version is the fallback.
2. **More ways for a turn to end.** These are: quiet end, the trace, supersede, the send-away withdrawal of acted turns, and the grant-to-decline conversion. Each is re-checked under the lock and has full mutation proofs. One window remains: a call already committed to the tools queue runs even if Send away lands a moment later. That is the same as for a Required turn today.
3. **A working turn now outlives its engagement (M1).** An acted turn ignores idle and drift until it ends. A runaway turn is bounded by `MaxSteps`, card lifetimes, Send away, and the step limit failing loudly. This interprets ruling 2 ("an Optional turn runs only while engaged"), and is flagged for the owner.
4. **The 60 s card versus real latency** (S5, client clock skew). The server is authoritative, and 60 s may prove too short; it is a config key.
5. **Engagement never lapses for an agent that keeps posting** (design should 7, declined). Revisit if it shows in use.
6. **The one-writer guard is coarse.** The second agent must be named to write on that message.
7. **Supersede by anyone.** Any person's message that queues the agent withdraws its unacted card.
8. **The trace says that a turn acted, not what it changed.** The details and diff view is a deferred follow-up (see Not in scope). It needs the sandbox to keep each turn's before and after state, and it builds on `ActedCalls`.
9. **The anchor and the acting sentence are prompt copy.** No test proves the model obeys. Manual steps A1, A2 and C5 are the evidence.

## Not in scope

- Changing the drift or idle rules for new work (design should 7).
- Fable's minimum safe version (the fallback for Risk 1).
- Cancelling scheduled timers (S2).
- Required turns.
- **"View details" for a turn that acted** (what changed, which files and targets, a diff). This is deferred. It would read `TurnRecord.ActedCalls`, plus each call's stored arguments, by the turn id on the trace message. A real diff also needs the sandbox to keep each turn's before and after state; today it keeps only a fingerprint and an undo point.

## Rulings on Fable's plan review (controller, 2026-11-14)

- **M1 accepted.** An acted turn stops only on a real Send away (`thread.Dismissed`). An idle or drift lapse does not end a working turn. An unacted turn that lapsed ends "not-engaged", in words that do not say "sent away". This is applied in Task 3 (the reply-time check), Task 4 (the step write), Task 5 (ask time) and Task 6 (the `"sent-away"` rule, keyed on `Dismissed`), through `TurnActs.StopsFor`. It interprets ruling 2, and is listed in Risks for the owner.
- **M2 accepted.** `TurnRecord.Changed` ("ran a changing call") is a separate stored fact from `Acted`, and `ActedCall.Changes` records the same per call. `Claims` and the "made changes" trace key on it; a grant-only turn has its own true lines. Task 9's race test is rebuilt by appending events.
- **M3 accepted.** `CheckTurnHandler.cs:63` is the sixth notice site. `InterruptedTurn.Acted` is a required parameter, filled from `MayHaveActed`. Task 3 adds the watchdog row and its mutations.
- **M4 accepted.** Send away cascades for all of the agent's cards. An acted turn's card is declined with the normal move-on, so the turn stops at once with its trace. A grant for a dismissed agent becomes a decline. `send_away_ends_an_acted_turn_parked_on_a_card` replaces the old pin.
- **M5 accepted.** Each defect is fixed in place:
  - one-ask now has one card and one refused call (should 2);
  - the agent-scope tests assert `Tracked.Sent`;
  - `PostMessage` has a commit-failure test;
  - the acted `turnCompleted` has a hub assertion and a mutation;
  - 5a scripts unposted text;
  - Task 2 has an "equal is accepted" row;
  - the expiry reference is `ApprovalDecisions.cs:51`;
  - the lock helper is `UntilWaitingOnLockAsync`.
- **M6 accepted.** Pi is not used. Tasks 2 and 10 are Sonnet, and the model policy, task list and headings match.
- **Plan shoulds 1-7 applied:**
  1. The card task (now 8) comes before the full offering (now 9). The tasks are renumbered.
  2. One-ask refuses the second call and the turn waits on the first, checked after the cover lookup.
  3. The client shows an everyone-failure without a bubble (`turnFailed.everyone`), with two Vitests.
  4. Both S3 halves are tests, and the deploy checklist has the rollback-settle line.
  5. A codegen baseline is saved before each task and diffed after.
  6. Task 2 has the initialiser and pins it.
  7. Task 1b adds U+FF02 and U+301D to U+301F. Task 1 is done as `316a6b3`, so this is its own small Sonnet task.
- **Declined:** none.

## Departures from Fable's design review (reasons)

- **D1. The capability change is split across Tasks 5 and 9; the one-writer guard ships with the offering in 9.** It cannot be shown red before changing tools are offered, and the offering must never ship without it.
- **D2. The trace is a fixed line, never the unposted text** (which is documented as never shown). It has four variants: changed or only approved, crossed with quiet or sent away (M2).
- **D3. The one-writer predicate is `Claims`** (changed, or a changing call open), **not "completed".** A turn that only replied has not done the work.
- **D4. The bubble is cleared by a new `turnEnded` event,** because `turnCompleted` reloads checkpoints (`store.ts:175-180`).
- **D5. `Settled` includes `TurnPassed`, as defence in depth.** Fable's "Settled unchanged → test 5" mutation is replaced, because no acted turn ends in `TurnPassed`. The guard is "trace replaced by `TurnPassed` → 5a red", plus a pure test of `Settled`.
- **D6. Should 3 is a step of Task 5,** because the four tests that reference the constant are rewritten there.
- **D7. Design should 7 is declined:** it changes listening in every room. M1 covers the opposite problem.
- **D8. Card life is fixed when the card is asked,** from the stored `Acted`.
