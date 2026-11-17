# Review: scheduling S1 plans (Plan A = Opus, 55b17e8; Plan B = local 27B)

Reviewer: Fable. Read against `origin/dev` **683cee7** (the plans were written at 313b81c; PR #48 has merged since),
the spec `2026-11-16-scheduling-design.md` and its review, the Wolverine 6.64.0 and Marten 9.59.0 XML docs in the
NuGet cache, and the skills `wolverine-messaging-recurring-schedules`, `wolverine-messaging-logical-deduplication`,
`critterstack-troubleshooting-concurrency`. Nothing was run; no plan or spec was edited.

**Verdict: merge Plan A, with the edits in "Must change before building". Take five small things from Plan B.
Plan B is not mergeable.**

## What I verified

Plan A's citations are right, almost to the line: `TurnContextBuilder.cs:16-17/:35`, `TurnLoader.cs:124` (the `Build`
call is at `:69`, not `:68`), `ApprovalHandlers.cs:245-249`, `:283`, `:370-389`, `:481`, `TurnWriter.cs:87-88`,
`DecideNextHandler.cs:118` and `:350-376`, `PromptBuilder.cs:161-168` and `:302`, `UrlProvenance.cs:38`,
`ToolSends.cs:51`, `Compaction.cs:126`, `CompactThreadHandler.cs:201`, `PromptHistory.cs:33`,
`ConversationThread.cs:146`, `AuthorNames.cs:20-25`, `HubTurnNotifier.cs:135/:152`, `ToolMessages.cs:7-15`,
`Program.cs:259` (Solo), `WorkspaceKey.Valid()`, `InitiatorKind.Job` (exists, unused), `Refusals.NotFound/Conflict`,
`PutRoomSettingsEndpoint`, `TurnSettingsCheck`, `ToolReplies.MoveOnAsync`, Cronos 0.11.0 in the WolverineFx nuspec.
Every test class and web path it names exists.

Wolverine 6.64.0: `opts.Schedules.ScheduleRecurring(name, cron, factory)` returns a `RecurringMessage`;
`.SkipWhileRunning()` implies the timer agent and **invokes** the occurrence inline (`InvokeAsync` semantics: no inbox
row, no error policy, no dead letter; "a handler that never returns stops the schedule"). Plan A's registration line,
its read-only tick and its bounded read match this. The first schedule sets `MessageDeduplicationMode = CompareByHash`
(two new tables); it deduplicates only messages that carry a deduplication id, so repeated `ClaimJob(JobId)` messages
are not dropped.

Null `TurnKey` and `StandingKey` give no cover at `ApprovalHandlers.cs:396-406`, so the card design is sound.
`Meshstead.Agent` does not reference `Meshstead.Tools`, so the check must cross by message: the spec's
`RunCheck`/`CheckDone` is right, and Plan B's inline check would not compile without a new project reference.

Changed on dev since the plans: `ReturnTypeTests` is now on dev (Plan A says it is not);
`CallerMiddlewareTests` is in `Architecture/`; `Converted` and `WireSurfaceTests.Routes` (71 routes) still exist.

## Plan A: must change before building

### Critical

**C1. The `Job` version check is described backwards, and as written every claim is silently thrown away.**
Task 3 makes `Job : IRevisioned` and says "if `Store` does not check the version, use `UpdateRevision`". The
concurrency skill says the opposite: with numeric revisions, storing a loaded document whose `Version` was not bumped
**always** fails ("`Store(loaded)` with no change to `Version` fails even when nobody else wrote"). Task 4's
`ClaimJobHandler` returns `Update<Job>` and discards `ConcurrencyException`, so no job would ever be claimed and
nothing would say why. Six documents on dev already use `UseOptimisticConcurrency(true)` (`Program.cs:176-223`); none
uses `IRevisioned`.
*Edit (Task 3, Tech Stack, Task 5):* `Job` has `[Version] public Guid Version { get; set; }` and
`opts.Schema.For<Job>()…UseOptimisticConcurrency(true)`. Delete "numeric revisions" from Tech Stack and the fallback
sentence from Step 1. `job_manage`'s `version` argument is that Guid as text. Keep `two_writers_of_one_job_conflict`,
and add `a_stale_job_stored_through_a_returned_update_conflicts` so the check is pinned in the handler shape
(loaded in `LoadAsync`, written by a returned storage action), not only with two raw sessions.

**C2. Between Task 5 and Task 6 a lost run sticks a job for good.** Task 4 says "expired leases are Task 6", but
Task 5 is where "scenario 1 and a one-shot reminder run live". In that window a lost `RunJob` or a turn that ends
without `JobRunEnded` leaves `Run` set for ever: this is the spec review's C1 again. `DueAsync` also keeps returning
those jobs, oldest first, so 100 of them stop every other job.
*Edit:* move the three lease branches (unsettled turn: extend; settled: close with its outcome; no turn: `failed`)
from Task 6 into Task 4's `JobRuns.Claim`, with `a_job_turn_waiting_for_approval_keeps_its_run_and_raises_no_second_card`
and a lost-run row. "Unsettled" must name `Queued`, `Started` and `AwaitingApproval`: twenty jobs sharing one Briefs
chat queue behind each other for longer than 15 minutes. Task 6 keeps the ladder, outages, the streak and skip.

### Important

**I1. "Owner alone" for the reply rests on a room check nobody makes.** The reply is posted with `Scope.Room`
(`DecideNextHandler.cs:348`). It is owner-only only because the chat is in the owner's private room. Task 1's builder
checks the audience, not the room. *Edit (Task 1):* a job trigger is refused unless
`room.Id == Room.PrivateRoomId(ActsFor, agent)`; test `a_job_trigger_outside_its_owners_private_room_starts_no_turn`;
mutation: drop the check. (Plan B has this guard.) S3 loosens it on purpose.

**I2. Three gaps in `job_manage` (Task 5).**
- `pause` is missing from the "Not yours" list, and it asks no card. Add it, with `pausing_another_persons_job_is_refused`.
- A guest can own a job. Spec §2 and review M9 say never. Refuse a guest speaker before any card; one test.
- `update` must send `version` and "the whole definition", but `jobs_list` returns neither. Add version, cron or once,
  instruction and `on_card` to its output (its visibility is already `Person(speaker)`).

**I3. `RunCheck` must not go to the `tools` queue (Task 8).** `Program.cs:301-303` gives long tools their own queue so
slow calls "can't make an ordinary call wait past its start window". Eight two-minute checks would do exactly that to
people's chats. *Edit:* `opts.PublishMessage<RunCheck>().ToLocalQueue("job-checks")` with `UseDurableInbox()` and
`MaximumParallelMessages(2)`. This departs from the spec's wording ("to the `tools` queue"), for the repo's own reason.

**I4. Three mutation proofs cannot fail as written.**
- Task 4, "the claim without a version → `a_doubled_claim…` red": with deterministic ids two claims still start one
  turn. The test must assert what only the version check gives: exactly one `RunJob` leaves, and the loser's envelope
  is discarded. Rename it `a_doubled_claim_sends_one_run_job`.
- Task 2, "`Trim()` the `[SILENT]` match → its `" [SILENT] x"` row red": `Trim()` does not make that string match.
  See the decision below; the rows become `"[SILENT]\n"` (silent) and `"[SILENT] x"` (posts), and the mutation is
  `Contains`.
- Task 4, "the `Room` version dropped → `…share_one_briefs_chat` red": say how the race is forced (both runs loaded
  before either commits), or the test passes by luck.

**I5. The tick's batch can be filled by jobs it then skips.** The tick takes 100 and afterwards skips orgs with
`JobsPaused`. *Edit (Tasks 3 and 4):* the tick reads the paused org ids first and `Jobs.DueAsync` excludes them in the
query; add a paused-org job to `due_finds…`'s controls.

**I6. Small exact fixes.**
- Evidence and Shared files: base is 683cee7; `ReturnTypeTests` is on dev (no S1 entry, as planned); Task 3 also adds
  `Job` to `ReadPathTests.DeclarativelyGuarded`, which is what actually enforces "no `[Entity]` on `Job`" (from Plan B).
- Task 4: `ClaimJobHandler.Handle` returns `(IStorageAction<Job>, OutgoingMessages)`; `Storage.Nothing` is not an `Update<Job>`.
- Task 8: `JobPost` gains `bool Gated = false`, and `Core/Rooms/JobPost.cs` joins the Files list; today nothing "marks the turn as gated".
- Global Constraints: "Order: {1 → 2, 3} → 4 → {5, 6, 7} → 8" (Task 4 needs Task 3).
- Task 3 or 4 owns the pure `Pause`, `Resume(now)` and `RunNow` transitions; Tasks 5 and 7 run side by side and must call them, not write two copies.
- Questions: the cap question is settled (per job, 100,000 a day; Jeff, 2026-11-16). Move it to Decided.

**I7. The authority suite does not cover a card raised by a job's turn.** The spec's done-when asks for it. Add to
Task 4 (Authority): `a_card_raised_by_a_job_turn_is_its_owners_and_his_standing_rule_covers_it`, and to Task 5:
`an_admin_cannot_grant_another_persons_job_card`. (Both are in Plan B.)

## Plan A: optional

- **Split Task 8.** It spans the sandbox, `web_fetch`, two messages, a tool, a synthesized first step, the digest and
  the card. Make 8a [Sonnet] "`FetchAsync` extraction and the scratch workspace, no behaviour change", which can start
  on day one beside Tasks 1 and 3; 8b [Opus] is the gate. Nine tasks, same scope, a smaller risky review.
- **Settings to constants** (Plan B's shape). Only `DailyTokens` is configured; `Floor`, `Lease`, `TickBatch` and
  `CheckTimeout` become constants. That deletes the startup check and four knobs nobody asked for.
- **`OnCard = skip` could wait for S2**, where yolo defines "a card yolo doesn't cover". S1's done-when jobs raise no
  cards. It is the only S1 work in the approval refusal chain besides Task 5.
- **Task 5 could leave the `ReadOutside: true` constant alone** and write the refusal as
  `scope.ReadOutside && !scope.Approved`, as `SkillManageTool.cs:40` does: a card exists only if the fact was false
  when asked. That saves a stored-event field and five files. Plan A's version follows the comment at
  `ApprovalHandlers.cs:247`, so either is defensible; I would keep Plan A's.
- **Minor:** a one-shot in the skipped daylight-saving hour throws in `ConvertTimeToUtc` (refuse it with a sentence;
  one test); the floor's one-week scan misses `0,3 0 1 * *` (scan a year, stop at the first short gap); the history
  refusal should say "ask in a new chat" (a Briefs chat with an output post never clears with a new message); tokens
  from `TurnRecord` leave out compaction calls (the spec says `ProviderCallRecord`s); `JobsTick.Occurrence` is unused.

## Decided (default; Jeff can override)

- **`[SILENT]` is matched after trimming whitespace, and nothing else.** A model that adds a newline should not post
  "[SILENT]" every ten minutes.
- **Finished one-shots stay on the Jobs page until the owner deletes them.** The spec's seven-day cleanup is one line
  in Deferred; Plan A has no task for it and it needs a writing sweep.
- **A removed person's jobs are paused, not deleted** (there is no person-removal handler on dev). One line in Known gaps.
- **`ClaimJob` and `JobRunEnded(JobId, TurnId, …)` stay**, though the spec has no `ClaimJob` and keys the end by
  `RunId`. One commit per claim is the idiomatic shape, and `TurnWriter` knows the turn, not the run.

No question needs the owner.

## Fidelity to the spec

| Spec requirement (S1) | Plan A | Plan B |
|---|---|---|
| Weekly summary, Monday 8:00, owner's zone, DST | Tasks 3, 4, 5 | yes |
| One-shot reminder, ladder, posted as written | Tasks 4, 6 | yes, but retries are timed from the old `DueAt` |
| 10-minute check, nothing new costs nothing | Task 8 | **no**: posts the trigger and the output on every nothing-new run |
| `RunCheck` / `CheckDone` (§4, §5, §10) | kept | **dropped as "the first draft"; they are in the reviewed spec** |
| `job_check` returns the stored output, step 1, no model | yes | **no**: re-runs the check inside the turn |
| Refused after outside content (§3) | Task 5 | **missing** |
| Update bound to the job's version; resume asks | yes | **missing; resume has no card** |
| Source down is not the job's fault (§6, §11) | yes | **no**: "a failed fetch is the job's own fault", which §11 deletes |
| Kill switch at tick, run, run now, next step | all four | three (no next step) |
| `OnCard` wait or skip | Task 6 | missing |
| Never a guest | **missing (I2)** | prose only |
| Done one-shots deleted after 7 days | **missing (decided above)** | yes |

## A against B

| | Plan A | Plan B |
|---|---|---|
| Fidelity | High; two argued departures | Departs on the gate, the failure rule, cards, outside content |
| Citations | Right (one line off; base now stale) | Several wrong: `opts.ScheduleRecurring<T>(name, cron)` is not an API; workspace key `job:{id}:{run}` fails `WorkspaceKey`; `tools` runs 8, not 4; wrong test and web paths |
| Concurrency | Sound once C1 and C2 are fixed | Tick writes many commits inline; "run now" double-click claim is wrong (the id holds the time) |
| Privacy | Sound; I1 and I2 to add | `RunTurn` carries `Speaker` and `JobId` as message fields; 403 against 404 leaks that a job exists |
| Idiom | One endpoint per file, returned side effects, skills named | Five endpoints in one file (fails `LayoutTests`); tools "write in the turn's writer", which they cannot reach |
| Tasking | Eight tasks, mostly right; Task 8 too big | Task 2 is the whole touch list at once; Task 5 argues with itself mid-paragraph |
| Size | 373 lines | 236 lines |

**Take from Plan B:** the private-room guard (I1); `DeclarativelyGuarded` (I6); the two authority tests (I7); constants
in place of settings; and `a_job_turn_sees_another_jobs_trigger_as_the_owners_instruction` for two jobs sharing one
Briefs chat.
