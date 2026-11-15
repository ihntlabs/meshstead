# Engaged Agents Can Work, Simplified (plan v5)

> **Status: executed 2026-11-14** on `feat/engaged-agents-simple` (worktree `porchlight-wt/engaged-simple`, from `origin/dev` `d13ec80`).
> Tasks 0-4 shipped, then a whole-branch review (two Opus seats and a Fable read of the authority path) and one fix wave. The owner
> chose **option 2** for the stop gap (M3): Send away on a listening turn's approval card, plus the bubble button. **Where this text
> disagrees with the shipped code, tests or the README, they win.** Departures that shipped beyond the plan: (1) `ConversationThread.DismissedAt`,
> one derived snapshot field (a per-agent time, never cleared, additive) so naming an agent after Send away does not revive the turn it
> was sent away from (Fable F1); (2) a listening turn's history after the trigger keeps only its speaker's later messages and agents'
> messages, so another member's message never steers a running turn (owner ruling (b)); (3) the anchor is given on every listening turn;
> (4) the client retries Send away once on a 409 (there is no server-side retry pattern in the repo); (5) a sent-away listener's failures
> pass silently. Sizes: production net +148 lines (the archive: +551), tests about 47% of the archive's. Not built: stopping a running
> tool call, stopping a NAMED job with Send away, the bubble for a lapsed listener that is running (not parked) for someone who loads the
> page later (plan M3 residual). The sections below are the plan as written before execution.

> **Status: revised 2026-11-14 after Fable's plan review** (`.superpowers/sdd/plan-review-fable.md` in this worktree:
> APPROVE WITH CHANGES; every item applied, see "Rulings on Fable's plan review"). **Task 4's stop control is pending the owner's
> ruling** (M3). This plan replaces the archived 10-task plan
> (`docs/superpowers/plans/2026-11-14-engaged-agents-can-work.md` on `feat/engaged-agents-can-work`, 13 commits over `origin/dev`
> `d13ec80`, never deployed). It is written on `feat/engaged-agents-simple`, worktree `porchlight-wt/engaged-simple`, from
> `origin/dev` `d13ec80`. Planning only: no source or test file is changed by this commit.
>
> It is reconciled with Fable's v5 design review (`.superpowers/sdd/2026-11-14-engaged-agents-can-work/design-review-fable-v5.md`
> in the archive worktree, verdict SOUND WITH CHANGES). Where this plan departs from it, "Reconciliation with Fable v5" says so and why.

> **For agentic workers:** REQUIRED SUB-SKILL: use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans
> to implement this plan task by task. Steps use checkbox (`- [ ]`) syntax for tracking.

## Why a v5

The owner, verbatim: "Quiet rule and send away reliance probably would have been better. This is going to become unmaintainable
code." Earlier: "I'm feeling we're getting close to over engineering... or we've already jumped the shark." And then: "It's headed
to production as soon as we feel it's ready."

So v5 is judged as a **production multi-user product**: real users, guests, members who did not invite the agent, careless or
hostile messages, privacy between conversations. The simplification is about **maintainability** (fewer concepts, less machinery,
fewer redundant tests). It does **not** relax authority, privacy, or the ability to stop an agent.

The archive measured 4,459 lines added (about 624 production, 3,824 tests and web) in 37 files. Most of it built a second regime
inside a listening turn ("before it has acted" / "after"), with two stored facts to tell the regimes apart and three ways for a card
to die. None of that protected authority. What protects authority already exists and does not read `Mode`: the speaker owns the
card, `ApprovalAuthority`, each tool's guest refusal, the pinned audience.

## The goal (unchanged)

- Group rooms with several people.
- An invited agent (**engaged**: someone named it and it has not been sent away) can do real work, with full tools, on an untagged
  follow-up from any member. Its approvals go to the person who wrote that message.
- Unaddressed chatter does not spin up work.
- A person can stop an agent: **Send away**.

## The principle (owner-chosen): engagement = invitation

1. **An Optional turn that runs is an invited agent's turn.** It gets what a named (Required) turn gets: every tool, approval cards
   to the speaker with the normal card life (no second regime), "allow for this turn", and failures shown as for a named turn.
   One exception, for authority: a **standing rule** does not cover it (G6, below).
2. **`Mode` keeps only the pass semantics.** The quiet rule; it may stay silent (`stay_quiet`); not streamed; skipped at start if
   its agent is not engaged; the debounce ("newest only"); and, sent away while thinking, it says nothing.
3. **Prompt copy in the tail carries the "do not act on chatter" load.** No server guard decides whether a message was "for" the
   agent. What the copy is depends on the room (S8):
   - **always, on a listening turn:** `ListeningNote` ("answer when it's for you ... otherwise stay quiet"), the acting sentence
     (`ActingNote`, when a changing tool is offered), and the anchor;
   - **when the last three messages were all people's, from at least two people:** the "between people" sentence;
   - **only with other agents in the room:** the roster, "On this message" and the quiet rule (`QuietRule` is said only with mates,
     `PromptBuilder.cs:152-153`).

   So with two people and one agent, the walls are `ListeningNote`, `ActingNote` and "between people". Manual step 3 is run in a
   one-agent room too.
4. **One person alone with one agent in a shared room is not a listening case** (M5). An untagged message there gives a
   **Required** turn (`Addressing.cs:77`): it streams, Send away does not stop it, no Send away control shows on it, and standing
   rules apply. That is the owner's likely solo-builder case, and it behaves as a named turn does today.
5. **Send away is the stop.** A running listening turn stops at its next step when its agent has been sent away
   (`thread.Dismissed`). Send away also withdraws the agent's cards, turns a late grant into a decline, and works on an agent whose
   listening has lapsed but which still has a running or parked turn (the F2 hole). An idle or drift lapse matters only at turn
   **start** (already handled by `ThreadClaim`), never mid-turn.

**One predicate** carries rule 5 everywhere (Fable's G2):

```csharp
// ConversationThread (Core): the one stop rule. Read only under the thread lock.
public bool SentAway(TurnRecord turn) =>
    (turn.Mode ?? TurnMode.Required) == TurnMode.Optional && Dismissed.Contains(turn.Agent);
```

It is read at five places, all under the thread lock: the step write, the reply write, ask time, a person's grant, and the
`ExpireApproval("sent-away")` verdict. This is the archive's Task 9b "one policy function", cut down to its one surviving rule.

## Decisions: DROP / KEEP / SIMPLIFY

"Survives?" says whether the guarantee the piece protected still holds in production by another route, or is truly given up.

| # | Archive piece | Decision | Reason | Survives? (production) | Risk of dropping |
|---|---|---|---|---|---|
| 1 | `Acted` / `Changed` stored facts, `ActedCalls`, `OpenCall.Changes/.Target`, `RequestedCall.Changes`, `TurnActs` (Task 3) | **DROP** | Every reader is dropped or replaced. Settling: G5. Failure audience and bubble: "a tool step was committed" (`cmd.Step > 1`) plus the client's existing bubble rule. M1: `Dismissed` alone. | Yes, for settle, visibility and stop. | None for authority. The future "view details" diff loses a ready-made index; it can read each step's stored calls by turn id. |
| 2 | Trace lines (`TurnTraces`: "I made changes...", four variants) | **DROP** | The bubble's tool lines, the checkpoint/undo card (once G5 settles passes) and the acting sentence ("if you take it on, say so") are the trace. | **Partly.** A listener that changed files and stayed quiet leaves only the undo card. | People see an undo card with no words. Add-back is cheap (Risks). |
| 3 | Engagement re-check at the step write keyed on `StopsFor` with acted/unacted split (Task 4) | **SIMPLIFY** | One predicate (`SentAway`): stop on Send away only, never on a lapse. | Yes. | None. |
| 4 | Short card life (60 s) for an unacted listener; Task 2's `OptionalApprovalLifetime` setting (deployed inert in PR A) | **DROP; remove the setting** | A second card regime for polish. A dead, startup-validated setting is a maintenance trap: a bad value can stop startup for a feature that does not exist. Keep the `ExpireHours > 0` check PR A added. | No (polish). Authority is untouched: a card is a question. | Stale listener cards wait 24 h like named ones. |
| 5 | Quiet end (an unapproved card ends a listener silently) | **DROP** | A deny moves on as for a named turn; the model is told and may say so. | No (polish). | An "I couldn't do that" line after a deny. |
| 6 | One-ask (one card at a time before acting) | **DROP** | Noise control. | No (polish). | Two cards from one listener step. |
| 7 | Supersede/withdraw by a newer message (ask time, `PostMessage` cascade, verdict) | **DROP** | Identical exposure to a named turn today; approving is an informed act. The start-time debounce stays (pass semantics). | No. | A card for an older message approved later. |
| 8 | Overtaken stop at the step write (ruling 7a) | **DROP** | Same as a named turn: work continues on the message it was given. A later "stop" message is in the listener's prompt (`includeLater`), and Send away is the hard stop. | Partly (prompt). | A listener finishes a job a person has since corrected in words. |
| 9 | One-writer guard (Task 9) | **DROP** | `OnThisMessage` already tells the second agent "X is still working on it", and G8 adds a quiet-rule clause. Turns on a thread are serialised, so no concurrent write. Same exposure as two named agents today. | **Only in the prompt.** | Duplicate or conflicting work by two agents on one untagged message. |
| 10 | "Unnamed" card label, countdown, expired/withdrawn lines, `ApprovalRequested.Unnamed` (Task 8) | **DROP** | No short life, so no countdown. The label is polish; it would have been a stored field. | No (polish). | A member gets a card and does not see why. |
| 11 | `TurnPolicy` consolidation (Task 9b) | **SIMPLIFY** | One predicate, `ConversationThread.SentAway`, with a five-row table test. No class. | Yes. | None. |
| 12 | Task 7: acting sentence + "between people" fact (`34d713a`) | **KEEP, cherry-pick as the branch's first commit (S4), then SIMPLIFY** | Now a load-bearing wall. Simplify: the "between people" sentence no longer needs other agents in the room. It is still said only when the last three messages were all people's, from at least two. A two-people-one-agent room is the commonest chatter case, and there it is one of only three walls (S8). | n/a | n/a |
| 13 | Send away for a lapsed but working agent (F2, Task 6 ruling) | **KEEP, simpler** | Fable's G3: record the dismissal unless already dismissed, not in the room, or the room is private (S3). No `WorkingAsync` query. | Yes. | n/a |
| 14 | Send away withdraws cards; a grant after Send away declines (Task 6, M4) | **KEEP** | Authority: the stop must hold while parked and against a grant racing the cascade. | Yes. | n/a |
| 15 | Ask-time engagement check (Task 5) | **SIMPLIFY** | `SentAway` first in the refusal chain, before any cover. | Yes. | n/a |
| 16 | `turnEnded` hub event, `turnFailed.everyone` payload (Task 3) | **DROP** | `turnCompleted` already clears a bubble and reloads checkpoints; the client already drops a failure with no bubble (`store.ts:188`), which becomes the audience rule. | Yes. | One extra checkpoint GET per working listener's end. |
| 17 | Mode-keyed failure audience at six sites, `InterruptedTurn.Acted`, `MayHaveActed` (Task 3, M3) | **SIMPLIFY** | Remove the `everyone` argument: every failure's plain message goes to everyone; the provider detail stays admins-only. The client shows it only when it has a bubble. | Yes; detail privacy kept. | A listener that fails before any tool stays silent, as today. |
| 18 | Settle a passed turn (`TurnWriter.Settled` + `TurnPassed`, D5) | **KEEP** (one line) | Without it a working listener that stays quiet, or a stopped turn, has no undo card. | n/a | n/a |
| 19 | Bubble on an acted resume, bubble when it changes things (Tasks 3, 9) | **SIMPLIFY** | Bubble when a listening step commits with calls; resume already sends it. | Yes. | n/a |
| 20 | The four "listening turns are Read-only" pins | **REWRITE**, never delete | They change meaning. | n/a | n/a |
| 21 | Old-row and unknown-member deserialisation pins | **DROP** | No stored field is added. | n/a | n/a |
| 22 | Standing rules on listening turns (archive ruling 3) | **CHANGE: named-only** (Fable G6) | The one uncarded path a guest's planted text plus a member's "ok" can reach. "Always" was consented to when only named turns could use it. "Allow for this turn" still works. | Authority kept. | More cards in a long untagged build. Lifting it later is deleting one condition. |
| 23 | Tool calls beside `send_message` dropped (`AskOptionalAsync`) | **FIX** (Fable G7) | With full tools, "On it" plus `terminal` would post "On it" and do nothing. | n/a | n/a |
| 24 | Send away stopping **named** turns | **NOT IN v5** | Needs its own authority answer (may any member stop another's named job?), private rooms, and a streamed reply. Task 4's controls appear only on listening turns, so they never imply it. | Unchanged from today. | The owner's builder scenario often starts named (or is a solo Required turn, principle 4); that job can't be stopped. A separate follow-up. |

## Reconciliation with Fable v5

Taken as written: G1 (offer, remove the Optional refusal), G2 (one predicate at the step write, reply write, ask time, grant), G3
(Send away always lands, cascade, no `WorkingAsync`), G4 (visibility with no stored fact, drop `!optional` from the step-limit
failure), G5 (settle passes), G6 (standing rules named-only), G7 (calls beat `send_message`), G8 (quiet-rule clause), trap 8
(stop only Optional turns), and the test list in its section 5.

Where this plan differs:
1. **A fifth predicate site: the `ExpireApproval("sent-away")` verdict.** Fable's G3 says "the handler declines only when Stopped".
   That is the same predicate, so this plan counts it.
2. **The Send away controls need to know the turn is a listening one** (trap 8 says they must not imply they stop a named turn).
   The client cannot tell today. The `turnStarted` hub payload gains `listening: true` for an Optional turn, and (Task 4, M3 option
   2) so does the approval view. Both are wire additions, not stored fields, and an old client ignores them.
3. **"Between people" without other agents.** Fable says keep the fact. In `34d713a` it is said only with other agents in the
   room. This plan moves it out of that condition (decision 12); its own three-message, two-people condition stays.
4. **`stay_quiet` beside a tool call stays silence.** Fable says calls win over `send_message`. This plan applies that to
   `send_message` only. An explicit "not for me" beside a call keeps winning, so nothing runs: the fail-safe direction.

Item 5 of the first draft (a private-room pin) is withdrawn: Send away is now a no-op in private rooms (S3).

## Survey at `d13ec80` (each row read in the file)

| Fact | Evidence |
|---|---|
| A listening turn is offered Read tools only. | `DecideNextHandler.cs:110-112` |
| A listening turn is refused every approval, before any cover. A null mode reads as Optional there only. | `ApprovalHandlers.cs:351`; constant `:72` |
| A grant is converted to a decline for an unchecked call; that is the shape the Send-away conversion copies. | `ApprovalHandlers.cs:135-136` |
| The standing-rule cover is looked up by the speaker. | `ApprovalHandlers.cs:377-380` |
| `ExpireApproval` carries a reason; the handler decides under the lock, and a reason that does not apply writes nothing. | `ApprovalHandlers.cs:538-553` |
| The reply write drops a listener's reply when it is not in `Engaged` (so a drift lapse drops it too). | `DecideNextHandler.cs:340` |
| The step-limit failure is Required-only. | `DecideNextHandler.cs:308` |
| `turnCompleted` is sent for Required only. | `DecideNextHandler.cs:375` |
| A listening turn shows no bubble at start; resume always sends one. | `RunTurnHandler.cs:95`; `ApprovalHandlers.cs:528` |
| Failure audience is keyed on Mode at five call sites (two of them through `InterruptedAsync`, from `ThreadClaim` and `CheckTurnHandler`). | `DecideNextHandler.cs:89,426`; `ApprovalHandlers.cs:524`; `CompactThreadHandler.cs:217`; `ITurnNotifier.cs:88` |
| `Settled` covers only `TurnCompleted` and `TurnFailed`; the settle handler tells the room when checkpoints change. | `TurnWriter.cs:104-105`; `SettleCheckpointHandler.cs` |
| The client clears a bubble on `messagePosted`, `turnCompleted` or `turnFailed`, and drops a `turnFailed` it has no bubble for. `approvalResolved` ignores its reason. | `web/src/features/chat/store.ts:159-190, 249-251` |
| `SendAway` is a 204 no-op unless the agent is in `Engaged`, and returns `(IResult, EngagementChanged?)`. | `SendAway.cs:21-31` |
| Naming the agent clears `Dismissed`; idle and drift endings are not in it; private rooms never engage. | `ConversationThread.cs:27,108-118`; `Addressing.cs:29-30` |
| `AskOptionalAsync` drops calls made beside `send_message` or `stay_quiet`. | `DecideNextHandler.cs:630-657` |
| `OnThisMessage` already says "X is still working on it". | `PromptBuilder.cs:318` |
| The inert short-card setting from PR A. | `RunTurn.cs:70-95`; `TurnConfiguration.cs:5-35`; `MeshsteadFixture.cs:203`; `TurnConfigurationTests.cs:55-85` |
| Pins that change meaning. | `ApprovalTests.cs:652,681`; `TurnAllowanceTests.cs:589,615`; `StandingApprovalTests.cs:645,657`; `WebFetchProvenanceTests.cs:430,443`; `OptionalTurnTests.cs:258` |
| `ExecuteTool` is sent from exactly two places: the step write and `Approvals.SendGrantedAsync`. The second is reached only from a person's grant and from a cover at ask time. So the step write, ask time and the grant cover every send (Fable, plan review). | `DecideNextHandler.cs:517`; `ApprovalHandlers.cs:223,409` |
| The documented `ApprovalDecided.Reason` values. | `TurnStepEvents.cs:103` |

## Salvage from the archive branch

Cherry-pick (by commit, onto this branch; never branch from the archive):
- **`34d713a` is the branch's first commit (S4)**, before Task 1, on the tree it was checked against. It holds Task 7: `ActingNote`,
  `mayChange`, the "between people" line, `ListeningExample`, and their tests. Its diff applies cleanly to `d13ec80` (checked with
  `git apply --check`). Its `DecideNextHandler.cs` hunk passes `mayChange: optional && offered.Any(t => t.Effect != ToolEffect.Read)`.
  - The tools part stays inert until Task 3 removes the Read-only filter.
  - The between-people line (with mates only, as cherry-picked) goes live at once. That is safe: it can only make a listener
    quieter.
  - Run Core, `*AgentPlatformPromptTests*` and the full Web suite on it before Task 1 starts.
- **From `6c64461`, the test seam only:** the `FakeChatClient.HoldCall` hunk and its `FakeChatClientTests` (about 57 lines).
  `6c64461` is the only archive commit that touches those two files, so
  `git checkout 6c64461 -- tests/Meshstead.Web.Tests/FakeChatClient.cs tests/Meshstead.Web.Tests/FakeChatClientTests.cs` takes
  exactly it. It goes in Task 1's commit.

Re-do in simplified form (read the archive as reference only, not cherry-picked):
- **Task 4's step-write stop** (`6c64461`, `4a32b7c`): only the refusal-chain line, `TurnPassed("sent-away")` and the early return.
  No acted branch, no trace line, no `TurnEnded`.
- **Task 6's `SendAway` change** (`bc4c140`): the `OutgoingMessages` cascade and the `ExpireApproval` verdict. The admission rule
  is Fable's G3 plus the private-room no-op (S3), not the archive's `WorkingAsync`.
- **Task 6's grant conversion** (`bc4c140`, `DecideAsync`), keyed on the predicate, declined as `Decline(null, ...)` (S2).

Not salvaged:
- `839e08b`, `3987be7`: acted facts, traces, `turnEnded`, the `everyone` payload. G4 and G5 replace them.
- `e09fa05`, `4720f58`: short card, quiet end, one-ask.
- The supersede half of `bc4c140`, and `060d231`.

The archive never built a Send away control for a working agent (its Task 8); Task 4 here builds one.

## Size and concepts

| | Archive | v5 estimate |
|---|---|---|
| Production lines added | about 624 | about **195 added, 55 removed** (net about +140). Of the 195, 74 are the cherry-picked prompt copy, and about 15 are Task 4's approval-view field. |
| Test and web lines added | about 3,824 | about **950** (of which about 250 are the cherry-picked prompt tests) |
| Total | 4,459 | about **1,150 (about 26%)**; production net about 22% |
| Tasks | 10 (+1b, 9b) | **4**, plus the cherry-pick as the first commit |
| Stored fields | 7 | **0** |
| New event, message or document types | 0 | **0** |
| New hub events | 1 (`turnEnded`) | **0** |
| Wire additions | 3 fields | **2**: `turnStarted.listening`, and `listening` on the approval view (Task 4, pending the owner's ruling) |
| New string values | many | `"sent-away"` as an `ExpireApproval.Reason` and `ApprovalDecided.Reason` (`TurnPassed` already uses it) |
| New code concepts | `TurnActs`, `TurnTraces`, two card regimes, quiet end, one-ask, supersede, one-writer, `TurnPolicy` | **one predicate** (`ConversationThread.SentAway`), two constants (`Approvals.SentAway`, `Approvals.SentAwayReason`) |
| Signature changes (codegen) | 1 | 1 (`SendAway.Post`) |

## Global Constraints

- **Branches and PRs.** One PR, `feat/engaged-agents-simple` to `dev`, from `origin/dev` `d13ec80` (re-fetch, and rebase if dev has
  moved). Never branch from `feat/engaged-agents-can-work`: it is an archive and is not merged. Each task is one or more commits,
  and the suite is green after each. Never push `dev` or `main`, never merge, never deploy.
- **Deploy points (M2).** The cherry-pick, Task 1 and Task 2 are each a safe deploy point. **Tasks 3 and 4 deploy together.**
  - After Task 3 alone, a listener whose listening lapsed while it works has full tools, no chip and no stop control: the server
    stop exists, but nobody can reach it.
  - Task 3's feature commit is **not split**. The Read-only removal, the `OptionalTurn` refusal removal and G6 land in one commit.
    Otherwise a standing rule could cover an untagged turn in between.
- **Models.** **[Opus]** implements Tasks 1-3 (locking, authority, persistence). **[Sonnet]** implements Task 4 (a wire-only view
  field, the client and docs; Pi may take the README paragraph). **Opus reviews every task before the next starts.**
- **Read the skills first:** `wolverine-http-fundamentals` and `wolverine-observability-code-generation` (Task 2's `SendAway`
  return type), `wolverine-handlers-fundamentals`, `marten-integration-testing`. Where they disagree, the pinned packages' docs win
  (WolverineFx 6.64.0, Marten 9.59.0).
- **The idiom plan's template notes bind** (`2026-11-13-wolverine-idiom-cleanup.md`):
  - lock-after-gate (note 24); `[NotBody]` on every parameter `Load` supplies; one endpoint per file;
  - "a failed commit sends nothing" for each kind of message an endpoint returns (45);
  - read-under-the-lock tests in the I1 shape (27, 52), with `UntilWaitingOnLockAsync` (`LockWaits.cs:34`);
  - never stand on a time edge (44); `PlayScheduledMessagesAsync` ignores delays (53);
  - verify every named mutation before citing it (26); check every premise against `origin/dev` (29).
- **Production floor (owner, 2026-11-14).** Every guard of authority, privacy or the stop keeps a **full mutation proof**: each
  guarded line has a named mutation that turns a named test red, and the report quotes both. That covers:
  - the predicate at its five sites;
  - the `SendAway` admission and cascade;
  - G6, the Read-only removal and the Optional-refusal removal.

  Prompt copy, visibility and the client get **sampled** proofs. A mutation whose test goes red only on copy, while the behaviour
  it names cannot happen yet, is a **text-only proof**: say so, and re-run it where the behaviour is live (M1).
- **Test integrity.** "A test that cannot fail on the bug it is named for is a finding, not a nit."
  - Copy is pinned case-sensitively (`ShouldBe`, ordinal). Where an expectation is built from a constant, one test pins the literal.
  - "X was not sent" is asserted on `Tracked.Sent` / `Tracked.Scheduled`, never only on a downstream effect another guard also
    produces.
  - No new `Task.Delay`. Where two writers race for one lock, order them deterministically: append the earlier one's event directly,
    then run the later one (S1).
- **Where tests run, always in the foreground.**
  - Core: `dotnet test --project tests/Meshstead.Core.Tests`.
  - Web, one class: `/home/jeff/source/porchlight/.superpowers/remote-test.sh <worktree> tests/Meshstead.Web.Tests --filter-class "*Name*"`.
    Watch the pid and output to the end; never end a turn "waiting".
  - Front end: `cd web && npx vitest run tests/<File>.spec.ts`, then `npm run typecheck`.
  - Before every commit: the full Web suite, plus Core and `npm test` when they changed. Known flake:
    `ChatDeleteTests.a_failed_erase_logs_no_path_and_finishes_when_tried_again` (run it alone before concluding).
  - Mutations: each in a fresh scratch worktree with a unique name; remove it and `~/remote-tests/<prefix>-*` afterwards (note 40).
- **Codegen baseline.** Before each task's first change, run
  `rm -rf src/Meshstead.Web/Internal/Generated && (cd src/Meshstead.Web && dotnet run -- codegen write)` and copy the folder to the
  scratchpad. After the task, run it again (exit 0) and `diff -r`.
  - Task 2's diff shows only the `SendAway` chain. Quote its outbox cascade and confirm it goes after the commit.
  - Task 4's diff shows only the approvals GET chain, if its view load changes; say which.
  - Every other task's diff is empty.
- **Stored compatibility.** No stored field, so no old-row pin is needed; say so in each report. No message type is added
  (`MessageNameTests`). No route, verb or status changes (`WireSurfaceTests`).
- **The head stays byte-stable.** Every prompt change is in the tail.
- **A Required turn is unchanged.** Each task that touches a turn path has a Required control.
- **Test data.** No personal names beyond the fixtures'. New agents are `ada`, `sage`, `scout`. No new package.
- **Commits** are `feat(turns): ...`, `feat(approvals): ...`, `feat(web): ...`, `test(...): ...` or `docs: ...`. Each body is a few
  `-` bullets, ending with `Claude-Session: https://claude.ai/code/session_01HwjZkVerD1h1gUTEJYzTox`.

## Review focus (every Opus review)

1. **The stop.** Can a sent-away agent still run anything: between the model call and the commit, while parked, through a grant
   racing the cascade, through a cover at ask time, or after its listening lapsed?
2. **Authority (structural, M4).** After Task 3, the **only** lines on the authority path that read `Mode` are G6 and the
   `SentAway` predicate. The reviewer greps `ApprovalHandlers.cs`, `ApprovalAuthority`, `ToolSends.cs`, `Workspaces.cs` and each tool's
   `ApprovalNeededAsync` for `Mode`/`Optional`/`Required` and lists every hit. Any other hit is a finding. The two pinned rows in
   Task 3 (a guest, someone else's scope) are spot checks, not the proof.
3. **Visibility and undo.** Does any listening turn that ran a tool end with a stuck bubble, no settle, or a failure nobody sees?
4. **Required unchanged.** The controls.
5. **No second regime.** No condition on "has acted", and no Optional-only card behaviour other than G6.

## Task list

| # | Task | Model | Risk | Depends on | Safe deploy point? |
|---|---|---|---|---|---|
| 0 | Cherry-pick `34d713a` (the prompt walls) as the branch's first commit (S4) | (cherry-pick) | LOW | none | Yes. Tools inert; the between-people line can only quiet a listener. |
| 1 | Send away stops a listening turn at its next step; a passed turn is settled | Opus | HIGH | 0 | Yes. It only refuses more, and keeps a drift-lapsed reply. |
| 2 | Send away always lands: cards withdrawn, late grants declined, no card after, lapsed agents reachable | Opus | HIGH | 1 | Yes. Listening turns are still Read-only and cardless. |
| 3 | An engaged turn works like a named one: full tools, the speaker's cards, visible work, the prompt walls, the inert setting removed. **One feature commit, not split** | Opus | HIGH | 1, 2 | **No: deploys together with Task 4** (M2). |
| 4 | A stop control for a working or parked listener (**option 2 by default, pending the owner's ruling**: Send away on a listening turn's approval card, plus the bubble button); README and docs | Sonnet | LOW-MED | 2, 3 | Yes, with Task 3. |

---

### Task 1 [Opus]: Send away stops a listening turn at its next step; a passed turn is settled

**Files.**
- Modify: `src/Meshstead.Core/Rooms/ConversationThread.cs` (the predicate); `src/Meshstead.Agent/Turns/ApprovalHandlers.cs` (only
  the two constants on `Approvals`); `src/Meshstead.Agent/Turns/DecideNextHandler.cs`; `src/Meshstead.Agent/Turns/TurnWriter.cs`.
- Salvage: `FakeChatClient.HoldCall` (see Salvage).
- Tests: `tests/Meshstead.Core.Tests/Rooms/SentAwayTests.cs` (new, small); `tests/Meshstead.Web.Tests/Api/ListeningTests.cs`;
  the `Settled` pure test beside the existing `TurnWriter` tests (grep `NextInLine` tests for the class).

**Interfaces.**
- `ConversationThread.SentAway(TurnRecord turn)`, as in "The principle". Its doc comment lists the five readers.
- `Approvals.SentAway = "You were sent away, so this was not run."` and `Approvals.SentAwayReason = "sent-away"`.

**Behaviour (each line is guarded).**
1. **The step write** (`DecideWithCallsAsync`'s write). Inside it, before anything is sent, compute
   `var stop = w.Stream.Aggregate!.SentAway(w.Record!)`. It is the **first** clause of the refusal chain:
   `stop ? Approvals.SentAway : held is null ? ...`. When `stop`:
   - every call is refused (stored as today, and `ToolCallCompleted(Refused, Approvals.SentAway)`);
   - append `TurnPassed(turn, Approvals.SentAwayReason)` and return before the `DecideNext` publish;
   - after the commit, notify `TurnCompleted(ctx)`, which clears any bubble and reloads checkpoints. Nothing is posted.

   The method gains no `optional` parameter: the predicate reads the mode from the record.

   **The "stopped" flag is reset at the top of the write lambda (S10),** as `started.Clear()` and `spoke = false` are, because the
   write can run more than once.
2. **The reply write** (`:340`): `optional && w.Stream.Aggregate?.Engaged.ContainsKey(...) != true` becomes
   `w.Stream.Aggregate!.SentAway(w.Record!)`. A listener sent away while thinking still says nothing. One whose listening lapsed by
   idle or drift while it worked now posts its reply: the lapse matters only at start.
3. **`TurnWriter.Settled`** also returns `TurnPassed` turns. Fix the doc comment: a passed turn may have run tools.
   `SettleAsync` is a no-op for a turn with no checkpoint.
4. **Doc (S10):** add `"sent-away"` to the `ApprovalDecided.Reason` list at `TurnStepEvents.cs:103`. Task 2 is its first writer;
   the doc goes in now so that the list never trails the code.

- [ ] **Step 1: write the failing tests.** The room is G (Jeff and Amanda), jules engaged by "@jules hi", then Amanda's untagged
  message. Script steps 1 and 2 as `echo_tool` calls (Read, so they run on a listening turn today).
  - Core `SentAwayTests.sent_away_stops_only_a_listening_turn_whose_agent_was_dismissed` (theory): rows {Optional, Required,
    null mode} x {dismissed, engaged, drift-lapsed (in neither)}. True only for Optional and dismissed.
  - `sent_away_between_steps_sends_no_more_calls_and_ends`. Hold step 2's model call (`HoldCall`), send jules away, release.
    Assert:
    - `Tools.Echo.Runs == 1`;
    - step 2's call is `Refused` with the literal `"You were sent away, so this was not run."`;
    - `TurnPassed` with reason `"sent-away"`;
    - `Tracked.Sent` holds no `ExecuteTool` for step 2 and no `DecideNext` for step 3;
    - `Tracked.Sent.MessagesOf<SettleCheckpoint>()` holds the turn;
    - the hub client receives `turnCompleted`.
  - `sent_away_while_the_step_waits_for_the_lock_is_seen` (I1). A holder session takes the thread lock. The step's commit waits
    (`UntilWaitingOnLockAsync`). The holder appends `AgentDisengaged(jules, Dismissed)` and commits. The step ends `"sent-away"`,
    and no `ExecuteTool` is sent.
  - `a_listening_turn_whose_listening_lapsed_between_steps_carries_on` (drift: `EngagementSettings.DriftMessages = 1`, two of
    Jeff's posts during the hold): step 2's call is sent (`Echo.Runs == 2`) and the reply posts.
  - `a_listening_turn_whose_listening_lapsed_while_thinking_posts_its_reply`: the same lapse during the final model call. The reply
    is posted, then `TurnCompleted`. (Today it is dropped: this pins the change.)
  - The existing `OptionalTurnTests.agent_sent_away_while_thinking_says_nothing` stays green, unchanged.
  - `a_named_turn_whose_agent_is_sent_away_keeps_working` (Required control): "@jules ..." with two scripted steps, Send away during
    step 2's hold. Step 2's call runs, and the reply posts.
  - Pure `settled_includes_a_passed_turn`.
- [ ] **Step 2: run them.** They must fail.
- [ ] **Step 3: implement.** Make the codegen baseline first.
- [ ] **Step 4: mutations (full).**
  - the step-write clause removed: `sent_away_between_steps...` goes red (Echo runs twice);
  - the predicate read from the thread loaded before the lock: the I1 test goes red;
  - the predicate keyed on `!Engaged`: both lapse tests go red;
  - the mode clause dropped: the Required control goes red;
  - the stop does not return before the `DecideNext` publish: the step-3 `DecideNext` assertion goes red;
  - the reply write left on `Engaged`: the lapse-while-thinking test goes red;
  - `Settled` without `TurnPassed`: the pure test and the `SettleCheckpoint` assertion go red;
  - the `TurnCompleted` notify dropped from the stop: the hub assertion goes red;
  - the null-mode default flipped to Optional: the Core null-mode row goes red.
- [ ] **Step 5.** Run `*OptionalTurnTests*`, `*ListeningTests*`, `*StepTurnTests*`, `*TurnClaimTests*` and `*HubTests*`, then the
  full Web suite and Core. Codegen diff empty. Commit:
  `feat(turns): an agent sent away stops at its next step; a lapse no longer drops a listening turn's reply`.

### Task 2 [Opus]: Send away always lands

**Why.** This is the stop button working for real (Fable G2c, G2d, G3; archive M4 and F2).

A listening turn cannot be parked on a card before Task 3, so most of these tests **seed** the parked turn by appending its events
(the `ApprovalTests.cs:663-671` pattern): `TurnStarted(..., TurnMode.Optional)`, `TurnStepDecided` with a `danger_tool` call,
`ApprovalRequested`, `TurnParked`. Task 3 adds the one unseeded end-to-end test (S6).

**M1: the ask-time proof here is text-only.** At this point the `OptionalTurn` clause (`ApprovalHandlers.cs:351`) still refuses
every listening card before any cover.
- The code goes in now, because it must be live before Task 3.
- The two ask-time mutations below ("clause removed", "clause after the covers") go red here **only on the refusal text**. The
  report says so.
- **Task 3 re-runs both** after the `OptionalTurn` clause is deleted. There the card and allowance assertions are real.

**Files.**
- `src/Meshstead.Web/Chat/SendAway.cs`. **Signature change, so codegen changes.**
- `src/Meshstead.Agent/Turns/ApprovalHandlers.cs`: `ToolApprovalNeededHandler` (refusal chain), `Approvals.DecideAsync` (grant),
  `ExpireApprovalHandler` (verdict).
- Tests: `tests/Meshstead.Web.Tests/Authority/SendAwayApprovalTests.cs` (new, `[Collection("meshstead")]`) and
  `tests/Meshstead.Web.Tests/Api/ListeningTests.cs` (the endpoint rows).

**Behaviour.**
1. **`SendAwayEndpoint.Post`** returns `(IResult, OutgoingMessages)`. Lock-after-gate and `[NotBody] Person caller` stay; add
   `[NotBody] Room room` (the gate already loads it, as `PostMessage.Post` does).
   - Closed thread: `(NotFound, [])`.
   - **Admission (G3 + S3).** `(NoContent, [])`, writing nothing, when any of these holds:
     - `room.Kind == RoomKind.Private`: Send away is a no-op in private rooms, and `Dismissed` keeps its meaning;
     - `thread.Dismissed.Contains(agentId)`;
     - `agentId` is not one of `room.Agents`.

     Otherwise append `AgentDisengaged(agentId, Dismissed, caller.Id, now)`. Whether the agent is engaged no longer matters: that is
     the F2 fix, for an agent whose listening lapsed but which is still working.
   - The cascade: `EngagementChanged(threadId)`, plus `ExpireApproval(threadId, p.TurnId, p.CallId, Approvals.SentAwayReason)` for
     each `p` in the locked `thread.PendingApprovals.Values` with `p.Agent == agentId`. The handler decides.
   - Doc comment: anyone in a shared room may send an agent away. It stops that agent's **listening** turns
     (`ConversationThread.SentAway`) and withdraws their cards. A named turn's card is left, and the named turn goes on.
2. **Ask time** (`ToolApprovalNeededHandler`, the refusal chain): the **first** clause is
   `thread.SentAway(record) ? Approvals.SentAway`, ahead of today's `OptionalTurn` line (removed in Task 3) and of every cover.
3. **A person's grant** (`Approvals.DecideAsync`, after the unchecked conversion at `:135`):
   `decision.Granted && thread.SentAway(record)` becomes
   **`ApprovalDecision.Decline(null, Approvals.SentAwayReason, Approvals.SentAway)`** (S2).
   - It is `null`, as the verdict's is: the record must not say the approver declined, and the owner gets no "X declined this for
     you" toast.
   - The approver gets 204, as with the unchecked conversion.
   - The call never runs. A deny is unchanged.
4. **`ExpireApprovalHandler` verdict**, after owner-left and room-archived, before the expiry check:
   `cmd.Reason == Approvals.SentAwayReason && scene.Thread.SentAway(scene.Record)` declines with
   `(null, Approvals.SentAwayReason, Approvals.SentAway)`.
   - The normal move-on follows: a denied result, then resume, then the next step's write or reply write stops the turn (Task 1).
   - Otherwise `NotFound`, and nothing is written.
5. **Client check (no change expected):** `onApprovalResolved` ignores the reason (`store.ts:249-251`). Confirm it and say so in the
   report.

- [ ] **Tests** (`SendAwayApprovalTests` unless noted). Seeded jules listening turn in G, parked on a `danger_tool` card owned by
  Amanda.
  - `send_away_withdraws_a_listening_turns_card_and_the_turn_stops`. Assert, in order:
    - `ApprovalDecided(Granted: false, By: null, Reason: "sent-away")`;
    - the denied result carries the literal `"You were sent away, so this was not run."`;
    - `ResumeTurn`, then the next step's reply is dropped, and `TurnPassed("sent-away")`;
    - `Tools.Danger.Runs == 0`;
    - `SettleCheckpoint` for the turn.
  - `send_away_leaves_a_named_turns_card`: the same, but the seeded turn is Required. The `ExpireApproval` is in `Tracked.Sent`, the
    handler writes no event, and the card is still pending.
  - `send_away_withdraws_only_that_agents_cards`: jules and sage each have a card. `Tracked.Sent.MessagesOf<ExpireApproval>()` is
    exactly jules's card.
  - `a_send_away_whose_commit_fails_sends_nothing` (note 45): arm `f.CommitFailure`. Neither `EngagementChanged` nor
    `ExpireApproval` is in `Tracked.Sent`.
  - `a_grant_after_send_away_is_a_decline` (S1: deterministic, no race).
    1. Append `AgentDisengaged(jules, Dismissed)` to the thread **directly**: no endpoint, so no cascade, and the card is still
       pending.
    2. Amanda POSTs the grant.

    Assert: 204; `ApprovalDecided(Granted: false, By: null, Reason: "sent-away")`; no `ExecuteTool` for the call in `Tracked.Sent`;
    no `approvalDecidedForYou` to Amanda.
  - `a_deny_after_send_away_is_still_a_deny` (sampled): reason `"denied"`.
  - `sent_away_before_the_card_is_asked_gets_no_card` (text-only here, M1). Seed a turn allowance that covers the call, append the
    dismissal, then deliver `ToolApprovalNeeded`. Assert: no `ApprovalRequested`; the denied result says `Approvals.SentAway`; no
    `ExecuteTool`.
  - Theory `a_send_away_withdrawal_that_does_not_apply_writes_nothing`. Rows: the agent re-named since (no longer in `Dismissed`);
    a Required card.
  - `ListeningTests.an_agent_whose_listening_lapsed_can_still_be_sent_away`. A drift lapse, with jules's step held. The POST gives
    204, `AgentDisengaged(Dismissed)` is appended, and the step stops (Task 1).
  - Theory `ListeningTests.send_away_records_nothing_when_it_cannot_matter`. Rows: already dismissed; an agent not in the room; a
    private room. Each gives 204, with no new event and nothing in `Tracked.Sent`.
- [ ] **Implement.** Make the codegen baseline first. Then run codegen (exit 0), `diff -r`, and read the generated `SendAway`
  handler: quote the outbox cascade and confirm it is sent after the commit.
- [ ] **Mutations (full; the two ask-time ones are text-only here, M1):**
  - the cascade removed: `send_away_withdraws...` goes red (the card stays pending);
  - the cascade for every agent: `...only_that_agents_cards` goes red;
  - the cascade sent on `IMessageBus` outside the transaction: the commit-failure test goes red;
  - the verdict without the predicate (reason only): the named-card test goes red;
  - the verdict keyed on `!Engaged`: the re-named row goes red;
  - the grant conversion removed: `a_grant_after_send_away...` goes red (`ExecuteTool` sent);
  - the conversion with `decision.By`: the `By: null` assertion goes red;
  - the ask-time clause removed: the ask test goes red **on the text only** (re-run in Task 3);
  - the ask-time clause placed after the covers: **not provable here** (re-run in Task 3);
  - the admission still requiring `Engaged`: the lapsed test goes red;
  - the already-dismissed check removed: that row goes red (a second `AgentDisengaged`);
  - the room-agent check removed: that row goes red;
  - the private-room check removed: that row goes red.
- [ ] Run the full Web suite, including `WireSurfaceTests` (the 204 is unchanged) and `GateLoaderTests`. Commit:
  `feat(approvals): Send away withdraws a listening agent's cards, refuses a late grant, and reaches an agent whose listening lapsed`.

### Task 3 [Opus]: An engaged turn works like a named one

**Why.** The feature: G1, G4, G6, G7 and G8, the prompt walls, and one card regime.

**Deploy (M2).** Not a deploy point on its own: it deploys together with Task 4. Its feature commit is **not split**: the Read-only
removal, the `OptionalTurn` refusal removal and G6 land in one commit. Smaller commits are allowed only before it (the prompt moves,
the setting removal) and after it (test-only).

**Files.**
- `src/Meshstead.Agent/Turns/PromptBuilder.cs` (on top of the cherry-picked `34d713a`): the between-people line moves out of the
  mates condition; the quiet-rule clause.
- `src/Meshstead.Agent/Turns/DecideNextHandler.cs`: offering `:110-112`; step limit `:308`; `TurnCompleted` `:375`; failure sites
  `:89` and `:426`; the bubble after a calls commit; `AskOptionalAsync`.
- `src/Meshstead.Agent/Turns/ApprovalHandlers.cs`:
  - delete the `OptionalTurn` clause (`:351`) and constant (`:72`);
  - the standing-rule cover gains `(record.Mode ?? TurnMode.Required) == TurnMode.Required &&` (G6);
  - failure site `:524`;
  - resume's `TurnStarted` passes the mode.
- `src/Meshstead.Agent/Turns/CompactThreadHandler.cs` (`:217`).
- `src/Meshstead.Agent/Turns/ITurnNotifier.cs`: remove the `everyone` parameter; `TurnStarted(TurnContext ctx, bool listening = false)`;
  `InterruptedAsync`.
- `src/Meshstead.Agent/Turns/RunTurnHandler.cs`: unchanged in behaviour (still no bubble at start for a listener).
- `src/Meshstead.Web/Chat/HubTurnNotifier.cs`: `turnFailed` always to everyone, with the detail to admins only; `turnStarted`
  gains `listening` when true.
- Remove the inert setting:
  - `RunTurn.cs`: `DefaultOptionalApprovalLifetime`, `OptionalApprovalLifetime`, and its two `ApprovalProblem` clauses (keep the
    `ExpireHours` clause);
  - `TurnConfiguration.cs`: the key read and the doc mentions;
  - `MeshsteadFixture.cs:203`.
- Tests:
  - new: `tests/Meshstead.Web.Tests/Api/EngagedWorkTests.cs`;
  - rewrites: `ApprovalTests.cs`, `TurnAllowanceTests.cs`, `StandingApprovalTests.cs`, `WebFetchProvenanceTests.cs`,
    `OptionalTurnTests.cs`, `TurnConfigurationTests.cs`;
  - re-run: Task 2's ask-time test with a real card and allowance;
  - prompt: Core `PromptBuilderTests`, Web `AgentPlatformPromptTests`;
  - grep for every `everyone:` in tests and fakes.

**Behaviour.**
1. **Offer (G1):** `offered = atLimit ? [] : agentTools`.
2. **Cards (G1):** the `OptionalTurn` clause and constant go.
   - A listening turn's card goes to the speaker (`record.Speaker`, as today), with `settings.ApprovalLifetime`.
   - "Allow for this turn" covers it.
   - The "mention me with @" refusal is gone.
3. **Standing rules stay named-only (G6):** the standing-rule cover lookup is skipped for an Optional turn, which then gets a card.
   "Always allow" pressed on a listener's card still makes the rule, but only @-named turns use it.
4. **Calls beat `send_message` (G7).** In `AskOptionalAsync`, the real calls (neither `send_message` nor `stay_quiet`) are returned
   to run when all of these hold:
   - `callsAllowed`;
   - the response has a real call;
   - the response has no `stay_quiet`.

   The `send_message` text, or the plain text, is kept as `Unposted`. `stay_quiet` beside a call stays silence. Update the doc
   comment.
5. **Visibility (G4):**
   - After a calls commit in `DecideWithCallsAsync`, when the turn is Optional and `started.Count > 0`, notify
     `TurnStarted(ctx, listening: true)` before the `ToolStarted` notices. The client ignores a duplicate.
   - Resume's `TurnStarted` passes `listening: record.Mode == TurnMode.Optional`.
   - After the final write, notify `TurnCompleted` when the turn posted or passed and `(!optional || cmd.Step > 1)` (replacing
     `if (!optional)` at `:375`). A listener that passes at step 1 sends nothing, as today.
   - Step limit (`:308`): `atLimit && reply is null` fails the turn in either mode. An Optional turn at the limit has used tools.
   - Failures: the `everyone` parameter is removed from `ITurnNotifier.TurnFailed`, `NullTurnNotifier`, `HubTurnNotifier` and every
     caller. Every failure's plain message goes to everyone, and the provider detail goes only to admins. The client shows a failure
     only for a turn it has a bubble for (`store.ts:188`), so a listener that fails before any tool stays silent.
6. **Prompt.**
   - `34d713a` as cherry-picked: `ActingNote` when an Optional turn is offered a changing tool.
   - The between-people line no longer needs mates. It keeps its own condition: the last three messages all people's, from at
     least two. With mates it goes before the quiet rule; without, at the end of the listening paragraph.
   - `QuietRule` gains the clause `", or when another agent is already working on it"` (G8). The exact placement and wording are
     pinned in the test. It is said only with mates, as the quiet rule is. `ListeningExample` follows.
7. **Removal:** the inert setting (decision 4). `Meshstead:Approvals:OptionalExpireSeconds` is no longer read; an existing value is
   ignored.

- [ ] **Tests.** `EngagedWorkTests` setup:
  - Jeff and Amanda in G;
  - jules (and, where needed, sage) `provider: "fake"`, with `write_tool`, `danger_tool`, `echo_tool` and `web_fetch` (composed
    addresses);
  - jules engaged by "@jules hi".

  The tests:
  - `an_engaged_listener_does_the_work_an_untagged_follow_up_asks_for`. Amanda posts "also handle the empty cart" untagged. Assert:
    - `write_tool` is in `OfferedTools`, and `Write.Runs == 1`;
    - the reply posts, then `TurnCompleted`, then `SettleCheckpoint`;
    - on the hub: `turnStarted` with `listening: true` before `toolStarted`, then `turnCompleted`;
    - the tail holds `PromptBuilder.ActingNote`.
  - `a_listeners_card_goes_to_its_speaker_with_the_normal_life`. Assert:
    - `Owner == Amanda`;
    - `ExpiresAt - At == Settings.ApprovalLifetime`;
    - the scheduled `ExpireApproval`'s `ScheduledTime == ExpiresAt`;
    - a non-admin member other than Amanda sees it with `CanApprove == false`.
  - **`send_away_stops_a_real_listener_parked_on_a_real_card` (S6, unseeded).** A real listening turn calls `danger_tool` and parks
    on its card. Send away. Assert:
    - the card is withdrawn (`ApprovalDecided(Granted: false, Reason: "sent-away")`, then `approvalResolved`);
    - `Tools.Danger.Runs == 0`;
    - `TurnPassed("sent-away")`;
    - `turnCompleted` on the hub.
  - **Task 2's ask-time test, re-run with the behaviour live (M1).** With an allowance covering the call, a listening call after the
    dismissal gets no card **and the allowance is not used** (no `ExecuteTool`). Both Task 2 ask-time mutations are re-run here, and
    both go red on behaviour, not text.
  - Theory `an_untagged_turn_meets_the_same_guards_as_the_same_message_with_at` (M4). Each row runs the same speaker and message
    twice, in **separate threads**: once untagged with jules engaged, once with `@jules`. It compares **outcome, refusal text, and
    the card's owner, target, tool, arguments, audience and keys** (never ids or times). Rows:
    - a guest speaker's workspace write: refused by `Workspaces.GuardAsync` in both;
    - a call on someone else's person scope: `Approvals.SomeoneElses` in both.

    These rows are spot checks. The argument is structural (Review focus 2).
  - `a_standing_rule_does_not_cover_a_listening_turn_and_does_cover_the_named_one` (G6): one rule; untagged gets a card; `@jules`
    runs by the rule.
  - `send_message_beside_a_tool_call_runs_the_call` (G7): the call runs, and the text is stored as `UnpostedText`, not posted.
  - `stay_quiet_beside_a_tool_call_runs_nothing` (sampled).
  - `a_listening_turn_at_the_step_limit_without_an_answer_fails_for_everyone`: with `MaxSteps = 1`, `TurnFailed` "step limit: ...",
    and a non-admin hub client receives `turnFailed`.
  - `a_listening_turn_that_worked_and_stays_quiet_is_settled_and_clears_its_bubble`: echo at step 1, `stay_quiet` at step 2.
    `TurnPassed`, `SettleCheckpoint` and `turnCompleted` on the hub; no message.
  - `a_listening_turn_that_passes_at_once_shows_nothing` (control): no `turnStarted` and no `turnCompleted` on the hub.
  - Dropped as bloat (S5): `the_same_message_naming_a_person_or_another_agent_gives_no_turn` (addressing is untouched) and
    `a_named_turn_is_unchanged`. The existing suite, G6's named half and Task 1's Required control cover named turns.
  - **Rewrites** (keep each test's intent, reverse its expectation, pin the literals):
    - `ApprovalTests.an_optional_turn_never_asks_for_approval` → `an_engaged_listener_asks_its_speaker`. The old literal at `:681`
      goes; assert the card instead.
    - `TurnAllowanceTests.a_listening_turn_gets_no_allowance` → `a_listening_turn_uses_its_turn_allowance`.
    - `StandingApprovalTests.a_rule_never_approves_on_a_listening_turn` keeps its name. Its expectation becomes "a card is asked of
      the speaker, and the rule is not used" (`:657` changes).
    - `WebFetchProvenanceTests.a_listening_turn_cannot_fetch_a_composed_address` →
      `a_listening_turn_fetches_a_composed_address_once_its_speaker_approves`.
    - `OptionalTurnTests.optional_failure_reaches_admins_only` → `a_listening_failure_is_told_to_everyone_without_the_detail`.
  - Prompt (Core):
    - the cherry-picked tests;
    - `the_between_people_line_is_said_without_other_agents_too`, with a one-person row that gives no line;
    - the quiet-rule clause, pinned with `ShouldBe`;
    - the `ListeningExample` pin, updated.
  - `TurnConfigurationTests`: delete the `OptionalExpireSeconds` rows and the default/key tests; keep the `ExpireHours 0` row.
- [ ] **Mutations.**
  - **Full (authority):**
    - the Read-only filter left in place: the work test goes red;
    - the `OptionalTurn` clause left in place: the speaker-card test and the rewrites go red;
    - the G6 condition removed: the standing-rule test goes red;
    - the G6 condition applied to Required too: its named half goes red;
    - the guest check in `Workspaces.GuardAsync` removed: the guest row's untagged half goes red, not only the `@` half;
    - the `SomeoneElses` clause removed from the refusal chain: that row's untagged half goes red;
    - Task 2's ask-time clause removed: the re-run test goes red (a card or an `ExecuteTool`);
    - Task 2's ask-time clause placed after the covers: the re-run test goes red (the allowance runs it).
  - **Sampled:**
    - the G7 condition removed: the `send_message` test goes red;
    - `!optional` left at the step limit: the limit test goes red;
    - the bubble notify removed: the work test's hub order goes red;
    - `TurnCompleted` left `if (!optional)`: the stays-quiet test goes red;
    - the `cmd.Step > 1` clause dropped: the passes-at-once control goes red;
    - `mayChange` hard-coded false: the work test's tail assertion goes red;
    - the between-people line put back inside the mates condition: the no-mates row goes red.
- [ ] Codegen diff empty (no handler signature changes; confirm). Run the full Web suite, Core and `npm test`. Feature commit:
  `feat(turns): an engaged agent can do the work an untagged follow-up asks for, with its speaker's approvals`.

### Task 4 [Sonnet]: A stop control for a working or parked listener; README and docs

> **Pending the owner's ruling (M3).** This task is written for **option 2**, the default. The alternatives:
> 1. accept the gap, describe it truthfully in Risks and the README, and add it to the manual script. Task 4 then keeps only the
>    bubble button and docs;
> 3. show bubbles for running and parked turns when a thread loads. That is a larger client and API change, and its own task.

**Why (M3).** A bubble exists only for people who were connected when the turn sent `turnStarted`.
- A listener parked on a card overnight loses its listening chip on the next person's message (an idle ending).
- Anyone who loads the page has no bubble.
- Denying the card does not stop the turn: it carries on.

So without a control on the card, a parked listener has no stop in the UI. Option 2 puts Send away where a parked listener always
shows: on its approval card. Cards are loaded from `GET /api/threads/{id}/approvals`, so the control survives reloads.

**Files.**
- Server (wire-only, read-only):
  - `src/Meshstead.Web/Chat/ApprovalView.cs`: a trailing `bool Listening`;
  - the approvals GET, which reads each pending card's turn mode: `LoadManyAsync<TurnRecord>` by the pending turn ids, under the
    same read;
  - `HubTurnNotifier.ApprovalRequested`: `listening` in the `approvalRequested` payload, from the record's mode. The handler passes
    it; no stored field.
- Client:
  - `web/src/features/chat/types.ts`: `TurnStartedEvent.listening?: boolean`, and `listening?: boolean` on the approval type;
  - `store.ts`: keep `listening` on the typing item;
  - `components/ApprovalCard.vue` and the typing bubble (`TypingBubble`, rendered from `Conversation.vue`).
- Tests:
  - an approvals-view test (exact JSON names, `listening` true for a listening card, false for a named one);
  - `web/tests/ApprovalCard.spec.ts`, `TypingBubble.spec.ts`.
- Docs: `README.md`; the addressing section under `docs/`, if it describes the Read-only limit.

**Behaviour.**
- A **listening** turn's approval card shows "Send away {agent}" beside its buttons, for everyone who sees the card. It calls
  `chat.sendAway(agent)`, the same action as the listening chip. The server withdraws the card (Task 2).
- A **listening** turn's bubble shows the same small "Send away" button, for the running-not-parked case.
- Neither shows on a named turn's card or bubble (trap 8). There is no private-room condition: a listening turn cannot exist in a
  private room (S3).
- No other client change: `turnCompleted` and `turnFailed` already clear the bubble; `approvalResolved` already ignores its reason.

- [ ] **Tests:**
  - server: `the_approvals_view_says_which_cards_are_a_listening_turns` (GET and hub, exact names);
  - Vitest:
    - `a_listening_card_offers_send_away_and_a_named_card_does_not`;
    - `a_listening_bubble_offers_send_away_and_a_named_one_does_not`;
    - `pressing_it_sends_the_agent_away` (the API is called with the thread and agent).
  - Confirm, by name, the existing pins that `turnCompleted` clears a bubble and that a `turnFailed` with no bubble is not shown. Add
    a pin only if one is missing (S5).
- [ ] **Sampled mutations:** the `listening` check dropped on the card (the named-card row goes red); on the bubble (the
  named-bubble row goes red); the mode read inverted in the view (the server test goes red).
- [ ] **README**, the shared-room paragraph (M5 wording). It says:
  - an agent someone has named keeps working with the group: an untagged follow-up from anyone gets its full tools, and its
    approvals go to whoever wrote that message;
  - **"Always allow" rules apply only when you name the agent with `@`.** A bare name, or no name, gets a card. "Always allow"
    pressed on such a card makes a rule that only `@`-named turns use;
  - Send away (on the listening chip, on its working bubble, or on its card) stops a listening agent at its next step and withdraws
    its cards. Work it already did shows in the undo card;
  - **alone in a shared room with one agent**, an untagged message is a direct request: it works as a named turn, Send away does not
    stop it, and "always allow" rules apply;
  - after 60 minutes idle, or 15 people's messages that don't involve it, it stops listening, but a job it has started finishes;
  - naming an agent with `@` is how you make sure it acts.
- [ ] `npm test`, `npm run typecheck`, and the full Web suite. Codegen diff: the approvals GET chain only, if its load changed (say
  which). Commit: `feat(web): Send away on a listening agent's card and bubble; docs for engaged agents`.

---

## Deploy checklist

**Already deployed in PR A (`d13ec80`):**
- the turn anchor (`316a6b3`) and its quote hardening (`7cf41fa`);
- the Optional refusal copy (change B);
- the **inert** short-card setting `Meshstead:Approvals:OptionalExpireSeconds` (`d0fd7f4`, `fafe748`). It is read and validated at
  startup and used by nothing.

**This PR:**
1. **Deploy points (M2).** The cherry-pick, Task 1 or Task 2 may be deployed alone. **Tasks 3 and 4 deploy together**, never Task 3
   without Task 4. Task 3's feature commit is one commit.
2. **Stored records.** No new field, document, event or message type. New string values only: `"sent-away"` as an
   `ExpireApproval.Reason` and an `ApprovalDecided.Reason`. No DDL, index or projection rebuild.
3. **Config.** `Meshstead:Approvals:OptionalExpireSeconds` is removed. A leftover value is ignored (it is read with a plain
   `GetValue`; nothing binds the section strictly). Check APPSVR2's environment and compose files and delete the key if it was set.
4. **Codegen.** The Dockerfile regenerates (`deploy/Dockerfile:22`).
   - Confirm `codegen write` exits 0, and that the `SendAway` chain carries the cascade.
   - Production runs Static with `AssertAllPreGeneratedTypesExist`.
5. **Wire.** `turnStarted.listening` and the approval view's `listening` are additive. Failures now reach every member as a plain
   message; the client still shows only those it has a bubble for. Client and server ship in one image.
6. **In flight at deploy.** Listening turns in flight are Read-only and continue; their next step is offered every tool. Named turns
   are unaffected.
7. **Rollback.** The previous image:
   - ignores a queued `ExpireApproval("sent-away")` (`NotFound`, harmless), but **has no grant check**: a card of a sent-away
     listener could then be approved. Before rolling back, check `PendingApprovals` for listening turns of dismissed agents and deny
     them, or accept the risk;
   - does not settle a passed turn. A working listener that passed on the new image keeps its settle, because the message was
     already sent; one that passes after the rollback has no undo card;
   - is Read-only for listening turns again. An `ExecuteTool` already queued still runs.
8. **Cache.** The head is unchanged. Tail copy changes (acting sentence, between people, the quiet-rule clause): no head miss.
9. **Release note for admins and members** (M5, S7):
   - untagged follow-ups to an engaged agent can now change things;
   - its cards now go to **the author of the untagged message**;
   - the "mention me with @" refusal is gone;
   - Send away is the stop, from the listening chip, the agent's working bubble, or its card;
   - "Always allow" rules apply only when the agent is named **with `@`**. One pressed on an untagged turn's card is used only by
     `@`-named turns;
   - a listening agent whose listening lapses while it works now **finishes and posts its reply**;
   - a working listener's **failure is shown to everyone**;
   - alone with one agent in a shared room, an untagged message works as a named one;
   - the undo card shows what changed.
10. **Backup and rollback routine** on APPSVR2 as usual. The owner deploys.

## Manual script for the owner

This needs **two people**: the owner and a second account (an invite to an alias, in a private window), plus one guest invite for
step 9.
- Room A has `builder` (workspace and sandbox tools) and `qa` (workspace and `web_fetch`).
- Room B has only `builder`.

Start with "@builder @qa hello" from the owner in room A, and "@builder hello" in room B.

1. **Untagged work from the other person** (room A). The second account, untagged: "Build a hello-world page in the workspace."
   Expected:
   - one agent takes it: a bubble with tool lines and a Send away button, then a reply saying what it did, then an undo card;
   - any card goes to the **second account**. It shows Send away. The owner sees it but cannot approve unless an admin.
2. **Follow-up.** The owner, untagged: "Also add a footer." Expected: the builder continues.
3. **Chatter, in room A and again in room B (S8).** The two people trade "lol nice", "brb coffee", "did you see the game".
   Expected: no tool lines, no cards, no bubbles, and no replies, or at most a greeting-style reply. Room B has no quiet rule or
   roster, only the listening note, the acting sentence and "between people", so watch it more closely.
4. **Stop mid-job.** A long untagged task; press Send away on the builder's bubble. Expected: it stops at its next step, the bubble
   clears, nothing is posted, and the undo card shows what it had done.
5. **Stop while parked (S9).** A task that needs a card; press Send away on the card (or the bubble). Expected:
   - the card disappears and nothing runs;
   - the turn resumes, spends one model call, and only then ends; the bubble stays until then;
   - nothing is posted.
6. **Lapse, then stop.**
   - A long task, then 15 short messages that don't name it. Expected: it finishes and replies.
   - Repeat, and press Send away on its bubble after the listening chip has gone. Expected: it stops.
   - **Parked overnight (M3):** leave a listener parked on a card, post a message after more than 60 minutes (the chip goes), and
     reload the page. Expected: the card still shows Send away, and pressing it stops the turn.
7. **Standing rule.** The owner allows `php.net` always on an `@qa` card, then asks untagged. Expected: a card (the rule does not
   cover it). With "@qa", no card. Then press "Always allow" on an untagged card. Expected: the next untagged ask still gets a
   card, and the next "@qa" ask does not.
8. **Deny.** Deny an untagged card. Expected: the agent may say it couldn't, and nothing ran.
9. **Guest.** The guest, untagged, asks for a workspace change. Expected: the same refusal as "@builder" would give.
10. **Named control.** "@builder ...": unchanged (streamed, no Send away on its bubble or card). Send away from the listening chip
    ends listening; the named job finishes.
11. **Solo builder (M5).** The owner alone in a shared room with one agent, untagged: "build X". Expected: it works as a named turn
    (streamed, standing rules apply, no Send away on its bubble or card).
12. **Two agents (risk check).** Both engaged in room A; untagged "fix the footer". Watch whether both change files.

## Risks (what the simplification gives up), and the checks that would add something back

| # | Given up or changed | Production judgement | Add back if, in the owner's room (or after release) |
|---|---|---|---|
| 1 | **Chatter is guarded only by the prompt.** A misread untagged message can cause an **uncarded** change (`write_file`, an undangerous `terminal`, list writes, `share_file`) before anyone can stop it. The archive could not prevent the first misjudged write either. In a two-people-one-agent room the walls are only the listening note, the acting sentence and "between people" (S8). | Real; the main risk. Bounded by those walls, the anchor, the bubble, Send away and undo. | Step 3 (either room) or 12 shows tool lines on chatter. First fix: the copy. Then: changing tools only after the turn's first reply, or a card for any changing call on a listening turn (one condition in the offering or a new approval need). |
| 2 | **One writer per message.** Two engaged agents may both work on one untagged message. | Same exposure as two named agents today; turns are serialised. Wasted or duplicate work, not corruption. | Step 12 shows both writing. First fix: the copy. Then: offer Read tools while another agent's turn on the same trigger is `Started` or `AwaitingApproval` (statuses already loaded by `TurnLoader`; no stored fact). |
| 3 | **No guaranteed line when a listener changed things and stayed quiet.** | Partly survives: bubble tool lines while it runs, the undo card after. | People ask "what changed?". Fix: on a pass at `cmd.Step > 1`, post one fixed line. No stored field. |
| 4 | **Listener cards are ordinary cards.** 24 h life; not withdrawn by a newer message; a deny lets the model reply; several at once; no "you didn't name it" label. | Polish; authority intact, since a card is an informed question. | Complaints about cards nobody asked for, or stale ones approved by surprise. First fix: card copy. Then a shorter life for all cards, or the supersede cascade (about 10 lines in `PostMessage` plus one verdict). |
| 5 | **Send away does not stop a named turn, nor the solo one-agent case** (principle 4). | Unchanged from today. No control offers it. | The owner needs to stop a named or solo build. A separate small feature: who may stop another's named job, and the streamed reply. |
| 6 | **A tool already running is not killed** by Send away; neither is an `ExecuteTool` already committed. | Never existed, for named turns either. | A long command keeps running after Send away. Its own feature. |
| 7 | **A stop spends at most one more model call** (the step that sees it, or the resume after a withdrawn card), and the bubble stays until then. | Cost only. | n/a |
| 8 | **Every passed turn is settled**, so there is one `SettleCheckpoint` message per listener pass. | Small load; `SettleAsync` is a no-op without a checkpoint. | Queue metrics show it. Fix: settle a pass only when `cmd.Step > 1`. |
| 9 | **A bubble exists only for people connected when the turn sent `turnStarted`** (M3). A listener parked overnight loses its chip on the next message, and a reload has no bubble. Denying its card does not stop it. With option 2, the card's Send away is the stop. A **running** (not parked) lapsed listener after a reload still has no control until it parks or ends. | With option 2: a narrow gap (running, lapsed and reloaded). With option 1: the ordinary morning-after case has no stop in the UI. | Reports of an unstoppable agent. Fix: option 3, bubbles for running and parked turns on load. |
| 10 | **Prompt copy is not proven obeyed.** | As before. | Steps 3 and 12 are the evidence. |

## What we are giving up (for the controller)

v5 gives up the archive's structural answers to "the agent misread the room". There is no server guard that one agent alone acts on
an untagged message. There is no guaranteed "I made changes" line when a listener works and then stays quiet. Listener cards get
no special short life, quiet ending or withdrawal on a newer message. In their place, v5 relies on what the owner chose: the prompt
walls (the listening note and acting sentence always, "between people" on people's talk, and the quiet rule and roster when other
agents are present), the visible bubble with its tool lines, the undo card, and a Send away that holds under the thread lock
everywhere a call can be sent.

Authority and privacy are not relaxed. After this PR, the only lines on the authority path that read the turn's mode are the
standing-rule exclusion and the Send-away predicate. Everything else (the speaker's ownership of cards, `ApprovalAuthority`, the
guest refusal, the someone-else's-scope refusal, the pinned audience) is the same code a named turn runs. The review checks this by
grep, and two rows spot-check it. Provider detail stays with admins. So what is truly lost is protection against misjudgement and
noise, not against misuse.

What stays as weak as today: Send away cannot stop a **named** job, or the solo one-agent untagged job, which works as a named one.
That is a deliberate follow-up, not part of this PR.

## Rulings on Fable's plan review (controller, 2026-11-14)

- **M1 accepted.** Task 2 keeps the ask-time code and says its proof is text-only there. Task 3 re-runs both ask-time mutations with
  the behaviour live.
- **M2 accepted.** Tasks 3 and 4 deploy together, and Task 3's feature commit (Read-only removal, refusal removal, G6) is not split.
  This is stated in Global Constraints, the task list, Task 3 and the deploy checklist.
- **M3: pending the owner.** Task 4 is written for option 2 (Send away on a listening turn's approval card, plus the bubble button),
  with options 1 and 3 named. Risk 9 is rewritten truthfully, and manual step 6 covers the parked-overnight case.
- **M4 accepted.**
  - The admin and archived-room rows are dropped.
  - The compared fields are named, and the two halves run in separate threads.
  - The real guards are mutated.
  - The claim is reworded: the argument is structural (Review focus 2), and the rows are spot checks.
- **M5 accepted.** "With `@`" for standing rules; the solo one-agent Required case (principle 4, README, release note, Risks 5,
  manual step 11); and "Always allow" on a listener's card making a rule only `@`-named turns use.
- **S1 accepted.** The grant test appends the dismissal directly, then POSTs the grant.
- **S2 accepted.** The converted grant is `Decline(null, ...)`, and the approver gets 204.
- **S3 accepted.** Send away is a no-op in private rooms. Reconciliation item 5, its test, and the client's private-room condition
  and Vitest row are removed. A private-room row joins the "records nothing" theory.
- **S4 accepted.** `34d713a` is the branch's first commit (Task 0).
- **S5 accepted.** The two named/addressing control tests and the bubble-clear Vitest (if already pinned) are dropped.
- **S6 accepted.** Task 3 adds the one unseeded end-to-end test.
- **S7 accepted.** The release note has the four missing changes.
- **S8 accepted.** Principle 3 says which walls exist in which room; manual step 3 runs in a one-agent room too.
- **S9 accepted.** Manual step 5 says the turn resumes, spends one model call, and the bubble stays until then.
- **S10 accepted.** `"sent-away"` joins the reason list at `TurnStepEvents.cs:103` (Task 1), and the stop's notify flag is reset per
  attempt.
- **Declined:** none.
