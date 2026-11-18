# Meshstead: scheduled jobs (M2 design)

Status: proposal after Fable's reviews (`…-scheduling-design-review-1.md`, `…-approval-modes-design-review-1.md`).
Docs only; checked against `origin/dev` 3c314fc. Reads with main design §8, roadmap M2, the connections step back
and skills plan Task 10. Calls not marked **Decided (Jeff, 2026-11-16)** are *Claude's call*.

**Why now.** An agent that notices without being asked ("a weekly summary is a nice idea until you remember I will
never think of it on a Monday"), Jules's 23 Hermes cron jobs (`jobs.json`, read for shape only: mostly cron, 10
scripts with no model, 6 hash-gated), mailbox checks and the vendor follow-up all wait on it.

## 1. One primitive, and it is the framework's own machinery

**Why a sweep.** Wolverine's recurring schedules are static ("schedule *definitions* stay code-first"; runtime
control is only pause, resume and trigger: wolverinefx.net/guide/messaging/recurring, 6.64.0 XML docs), so a job
made in chat can't have one. A handler that schedules its own successor "dies permanently the first time its
envelope is discarded", silently. So one static schedule, `JobsTick`, once a minute, sweeps `Job` documents that
hold their own `NextRunAt`. A lost tick costs a minute and never ends a job.

**This is Wolverine's agent machinery; we write no agent.** A one-minute `ScheduleRecurring` runs on the timer agent
`wolverine-recurring-timer:///JobsTick` (`RecurringTimerAgentFamily`), on one node at a time; under `Solo` (ours,
`Program.cs:252`) the single node starts it. It is registered with `.SkipWhileRunning()` (a throwaway compile
against 6.64.0 showed `OverlapPolicy = SkipWhileRunning`, `ExecutionPath = Timer`): the agent invokes each
occurrence inline and skips any that come due meanwhile, with no inbox row and no dead letter (a failed tick is
logged and the next one runs). Catch-up-once lives in our sweep, because the framework "never back-fills". Operators
get pause, resume and trigger free (`IRecurringScheduleControl`). The `Job` version check covers the brief double
run while the agent moves between nodes.

**Not chosen.** A custom `SingularAgent` loop re-writes the timer, dedup id, span and controls. A per-job
`IAgentFamily` turns chat-made records into live agents, and the next run must still live in the document for
catch-up. Exclusive-node listeners "are not supported for local queues" (`NotSupportedException`), and `jobs` is
one.

**Delays tied to an event stay durable delayed messages**, as today: approval expiry, the turn lease, retries, erase
sweeps, the skills reviewer's 30 quiet minutes. Each checks on arrival; jobs copy that handler shape.

**Schema change for the plan to name:** the first static schedule provisions `wolverine_recurring_messages` and
turns on `CompareByHash` dedup, which provisions `wolverine_deduplication_hashed`. **Cron times** come from Cronos
0.11, already a Wolverine dependency (`GetNextOccurrence(from, zone)` handles daylight saving). A future token
refresh should be a sweep like this, not a daily chain.

## 2. The Job record (S1)

One Marten document, with optimistic concurrency and indexes on `Owner` and `(State, NextRunAt)`. The due query, lease arm included, is served by the `(State, NextRunAt)` index; no index on `Run.ClaimedAt` is declared, because Postgres never chose one:

| Field | Meaning |
|---|---|
| `Id`, `OrgId`, `Owner`, `Agent` | One person of the org and one agent |
| `Name` | Free text; copied into every post, so old posts keep it |
| `Schedule`, `TimeZone` | `Once(at)` or `Cron(expr)`; the zone is the owner's at creation, stored |
| `Instruction` | What the agent does each run, as confirmed on the card or, for a plain job, written from the owner's own words in a clean private chat (friction slice 2). Null: the job posts the script's output, no model |
| `Check` | Optional: `{ Fetch: up to 3 URLs, Script: text up to 8,000 characters }`, exactly as in the approved call (§5) |
| `OnCard`; `Approvals`, `YoloSince` | `wait` (default) or `skip` (§7C). **S2:** `ask` or `yolo`, set on the Jobs page ~~with a step-up~~ (**Decided (Jeff, 2026-11-18): "Yolo no passkey"**: no passkey step-up) |
| `ThreadId` | The owner's "Briefs & alerts" chat with that agent, created on first run |
| `State` | `on`, `paused` (by whom, why), or `done` (a finished one-shot, deleted after 7 days) |
| `NextRunAt` | UTC, computed by code only |
| `Version`, `Attempt` | Marten's version (an update card is bound to it, §3); a one-shot's ladder position (§6), kept between runs |
| `Run` | `{ RunId, DueAt, ClaimedAt, TurnId? }` or null: the overlap lock and the run lease |
| `Last` | `{ DueAt, RanAt, Outcome, MessageId?, Error? }`. Outcome is one of `posted`, `nothing-new`, `failed` or `over-budget`. Error is a fixed sentence from code |
| `FaultStreak`, `Digest` | The job's own faults in a row (§6); the last accepted output hash and when it changed |
| `TokensToday`, `TokensDay` | Input plus output tokens from this job's `ProviderCallRecord`s, per day in the owner's zone |

No run-history table: the chat is the history. "Late" is shown from `DueAt` and `RanAt`, not stored as an outcome.

## 3. Who may create, change and delete

- **The owner only, and in S1 only in their private chat with the agent.** Two tools mirror
  `skill_view`/`skill_manage`: `jobs_list`, and `job_manage` (create, update, pause, resume, delete). Elsewhere they
  answer "ask me in our private chat", so no list or card shows one person's jobs to a room.
- **The card is the confirmation.** `job_manage`'s `ApprovalNeed` has Target `Person(speaker)`. The server writes
  its Reason from the parsed definition: the name; the schedule in words ("Mondays at 8:00, Eastern") with the next
  three runs; the instruction; the check's URLs and the script's **full** text (folded); and the budget. All of it
  is in the call's arguments, so what is approved is exactly what is stored; a script over 8,000 characters is
  refused before any card, and so is a URL that fails `web_fetch`'s own checks (http or https, 2,048 characters, no
  key shape); the run checks again. An `update` carries the whole definition and the job's `Version`; the card shows
  the change against that version, and the grant is refused ("the job changed; ask again") if the version moved.
  - A create, update, resume or delete that asks has a need with **no `TurnKey` and no `StandingKey`**, so no
    allowance, standing rule or yolo can answer it (approval modes §2). An update shows what changed.
  - **What asks (friction slice 2, owner ruling 2026-11-18: "Hermes is the guiding star").** A *plain* job (no
    check: it only runs its instruction, on a schedule or once) is created, changed or resumed **at once** when the
    owner asks in their own words in a chat that has read nothing from outside, and the tool's answer has the agent
    say `Set up {name}: {schedule}. It does: {instruction, cut to 200 characters}. You can pause or delete it on the
    Jobs page.` (`Changed …`, `Turned … back on`). **A delete** in the owner's own words in such a chat asks nothing
    for any job, with a check or without (coordinator ruling after review 1: deleting only reduces what can run, as a
    pause does); its answer says only that it is deleted. **At most one create per reply** goes without a card: the
    reply's no-card job has an id derived from the turn (`JobIds.NoCardJobId`), so a second create in the same reply
    is carded, and two at once store one (the other is told to ask again). "The owner's own words" is
    `JobTools.InPrivateChatBySpeaker`: the speaker's private room with this agent, heard by them alone, and the
    turn's one initiator is the speaker (`Initiators.BySpeaker`); never a job's run, an agent's turn, another
    person's message, a shared room (so never a listening turn) or a wider audience. **Every other create, update and
    resume asks:** a job with a check, before or after the change (adding a check is the one way an update widens
    what a job can do), any call after outside content, and a second create in one reply; and every delete from any
    other turn.
  - Pause asks nothing: it narrows.
  - A schedule that doesn't parse, or is below the floor, is refused before any card.
- **Carded after outside content** (friction slice 2, F2; it was a refusal). A `create` or `update` (and a resume or
  delete) in a chat that has read outside content waits on its card, so "look it up, then do that every morning"
  takes one card: a stored instruction replays unattended, so one proposed after reading a web page or mail is stored
  only once its owner has read it. For `job_manage` the reading is the reply's own (`ReadOutside`) **or the chat's
  mark** (`ConversationThread.ReadOutside`, `ToolSends.ReadOutsideFor`), since a page an earlier reply read is still in
  the prompt; this closes review 1's I1 gap for jobs. `skill_manage` keeps the per-reply reading.
- **What "outside content" can't see yet** (review 1, I1). It means the chat's mark, and the mark is set only by a result
  that came from outside (`web_fetch`, `web_search`, `job_check`, a result marked `FromOutside`), by a job's post that
  is not its trigger, and by `skill_view` of a skill kept after outside content with no card (`Skill.FromOutside`).
  It does **not** see: (a) **a command's network output** (`terminal`, `execute_code`: one-workspace Cut 4, the owner's
  ruling, stands); (b) **files and lists written by a chat that read a page** and read back in another chat
  (`read_file`, `list_read`: authority slice 2 Task 1b, planned, now load-bearing for the no-card job); (c) **a marked
  skill's description** (up to 200 characters, possibly written from a page with no card): it sits in the skills index
  in the head of every chat in that room (every room, once shared), and the index never marks the chat; only
  `skill_view` of the skill does (coordinator ruling after review 2, M5: document only, for the owner's Hermes trade:
  auto-saved skills are the point of F5). Words that reach a chat those ways count as the owner's own, so a plain job
  asked for after them is stored with no card.
- **The agent may propose a job unprompted** ("Want this every Monday?"), and sets it up only once the person says yes
  (the tool's description says so). A turn-level check can't tell a request from a proposal, so in a clean private chat
  it is not carded; the notice and the Jobs page are the fence. A job turn is offered
  neither `job_manage` nor `skill_manage`: a job can't make or widen jobs, and skills are learned from a person's
  corrections (the skill-save card at 791f5fb would otherwise stall every gated job). `Notify` (S2) may be proposed
  by the model, the card says "this can wake you during quiet hours", and nothing at run time sets it.
- **The Jobs page** pauses, resumes, runs now and deletes. "Edit" opens the private chat with "Change the job
  'Weekly summary': " typed in.
- **No admin job list in S1. Decided (Jeff, 2026-11-16).** A job's name is as private as its instruction; the org
  switch `JobsPaused` and the existing usage page cover "stop everything" and "who is spending".
- **Lifecycle is checked on arrival**, not by handlers that don't exist. `RunJob` pauses the job, showing the
  reason, if the owner has left the org or the private room, the agent has left, or the room is archived (lifecycle
  §4). A deleted Briefs & alerts chat is created afresh on the next run.

## 4. How a job runs

1. **The tick** (skipped while `JobsPaused`) takes up to 100 jobs, oldest first: `on`, no `Run`, `NextRunAt` passed,
   **or** `Run.ClaimedAt` older than the 15-minute run lease.
   - **A due job:** one version-checked commit sets `Run = { RunId = Hash(job, dueAt, attempt), DueAt, ClaimedAt }`
     and `NextRunAt` to the next occurrence **strictly after now** (null for a one-shot), and publishes
     `RunJob(JobId, RunId)` to the durable local `jobs` queue through the outbox.
   - **An expired lease:** with a turn, the turn's record decides (running or waiting for approval: `ClaimedAt`
     moves on a lease, so no second card piles up; settled: closed with its outcome). With no turn (a lost
     `RunJob`), the run is closed as `failed` and a one-shot gets its next attempt (§6). This doesn't depend on the
     schedule, so a lost one-shot or weekly run shows within 15 minutes.
2. **`RunJob` decides on arrival.** It drops the message if `JobsPaused` is on, the job is gone or not `on`, or
   `Run.RunId` differs; applies §3's lifecycle checks and the budget (§6); and runs the check, if any (§5, hard
   2-minute timeout, well inside the lease; it goes out as `RunCheck` and comes back as `CheckDone`). Nothing new
   sets `Last` to `nothing-new` and closes the run at zero tokens. Otherwise, **in one commit under the thread's
   lock**, it re-reads the job and compares `RunId` (a stale run loses here), posts the **trigger message** (id
   `Hash(RunId)`, author the new `AuthorKind.Job` with the job id, text the job's name and instruction) and cascades
   `RunTurn`, as `PostMessage` does.
   - The check's output is stored as an artifact scoped to the owner, and the turn's **first step is a call of
     `job_check`**, a catalog tool **always offered to a gated job turn** (read-only, returns that stored output;
     `BringsOutsideContent` on, `ProvidesAddresses` off). The history call is then legal for every provider, and the
     existing rules apply with no new path.
   - **Two kinds of job message, told apart by a stored field (`JobPart`), never by text.** The **trigger** (name
     and instruction, confirmed on the card or written from the owner's own words in a clean private chat) is the owner's scheduled instruction, and its links count as seen
     (`UrlProvenance`), so "check https://status.example.com each morning" doesn't ask every day. An **output post**
     (check output with no instruction) is outside content: later prompts show it inside the untrusted wrapper a
     tool result gets, never in the owner's voice; `UrlProvenance` takes no address from it; and a later turn whose
     history holds one counts as having read outside content (`ReadOutside`). Tests:
     `a_no_model_jobs_post_is_never_shown_to_a_later_turn_as_the_owners_words`,
     `links_in_a_no_model_jobs_post_are_not_seen_addresses`.
   - With no instruction, the output post goes up with no model and no turn, and the same commit closes the run
     (`posted`) and advances `Digest`, since no `JobRunEnded` will come.
3. **The turn is an ordinary turn.** `Speaker` = the owner and `InitiatedBy = [Job(jobId)]`, both **stored on
   `TurnRecord` when it starts and read from there**, never re-derived from a `Job` that may have changed since. The
   turn is `Required` (never debounced, and named for standing rules and yolo). The audience is the owner alone;
   tools are the agent's minus `job_manage` and `skill_manage`, plus `job_check` when gated. The job's prompt says
   that a call needing approval stops the job, so report a link rather than follow it. Visibility and skill rules
   are unchanged: the job sees its private room's skills and the agent's own (skills §4; the moved test
   `a_room_skill_is_unseen_by_a_background_job_of_another_room` lands here). Approvals use the existing card in this
   chat, the owner's private chat, under the owner's standing rules. An exact `[SILENT]` reply posts nothing, unless
   a yolo-covered call ran: then one line with the chips (approval modes §2).
4. **The end.** When `TurnWriter` settles a job's turn (beside Task 10's `ReviewSkills` hook), it publishes
   `JobRunEnded(JobId, RunId, outcome)` in the same outbox. It is ignored unless its `RunId` is current; it fills
   `Last`, clears `Run`, updates `FaultStreak` and adds tokens. **`Digest` advances only here, and only when the run
   ended `posted` or deliberately `[SILENT]`**: a failed, over-budget or interrupted run keeps the old digest, so
   the next run sees the change again.

**Pause and edit never clear `Run`**: the run in flight finishes or is stopped, and the lock goes when it ends. "Run
now" answers "already running" while `Run` is set. **Idempotent** by deterministic ids all the way down (run,
trigger message, turn via `TurnIds.ForTrigger`, `ToolRun` for writes): a redelivered `RunJob` finds its trigger and
the turn started in the same commit; a doubled tick loses its version check. **Traceable:** `RunJob`, `JobRunEnded`
and a job-started turn's spans carry `job.id` (`Audit(x => x.JobId)`), so a resume hours later from an approval tap
still links. Spans hold ids only.

**What must become real** (today only people start turns; each site gets a test with a job-authored message):
- `TurnContextBuilder.cs:16-17` refuses non-person triggers and gains a job branch; `:35` hard-codes `InitiatedBy =
  Person`, as do `TurnLoader.cs:124` (`NoticeContextAsync`) and `ApprovalHandlers.cs:279`. **S1 stores `InitiatedBy`
  on `TurnRecord`** (not stored today), and switches the yolo read to it (approval modes §1).
- `TurnContextWire` (`ToolMessages.cs:8-15`) has no `InitiatedBy`; it gains one, so the tools side (where the future
  connection resolver runs) sees the job root.
- `AuthorKind.Job` branches, by `JobPart`: `PromptBuilder.cs:163-168` (a trigger as the owner's scheduled
  instruction, an output post inside the untrusted wrapper; never `[<id>] text`) and `:302` (breaks a window like
  any non-person message); `UrlProvenance` (triggers only); `ToolSends.ReadOutside` (output posts in history);
  `Compaction.cs:126`, `CompactThreadHandler.cs:201`, `PromptHistory.cs:33`, `ConversationThread.cs:146` (drift
  counts), `AuthorNames.cs:22`, `HubTurnNotifier.cs:135/152`; a "Scheduled · <name>" chip in the web; and a `(job)`
  mark in Task 10's reviewer transcript that never counts as a person's correction.
- `TurnRecord.Speaker`'s doc ("the person whose message the turn answers") becomes "the person the turn acts for".

## 5. The cheap gate: one check, fetch then script

A check is **code that decides whether to wake the model at all**: a field, not a framework.
- **Fetch.** Each approved URL is fetched with `web_fetch`'s own host-side path: any public http(s) address, guarded
  on every redirect (at most 5), 2 MB cap, a key in the address refused; a LAN host only if an admin added it to
  `AllowHosts` (a public page redirecting to such a host is existing behaviour, accepted). **Decided (Jeff,
  2026-11-16):** no new concept. `web_search` is not built (planned M1c-2), so a search check waits.
- **Script** (optional), run in an **empty scratch workspace per run**: the script plus read-only input files
  `input/1.txt`… holding exactly the reduced text `web_fetch` gives the model (its links block and text), nothing
  kept afterwards, no network (the sandbox has none today). The digest carries state between runs, so a poisoned
  file can't persist, and the text lives in the job (only `update`, a card, writes it).
- **Where it runs.** `RunJob` (Agent) sends `RunCheck(JobId, RunId)` to the `tools` queue. `RunCheckHandler` (Tools)
  calls an extracted `WebFetchTool.FetchAsync(url)` (same transport and key checks, no `TurnContext`) and a new
  sandbox scratch run keyed by the run, under a 2-minute token (and a `StepTimeoutPolicy` above it); it answers
  `CheckDone(JobId, RunId, result)`, whose handler does the rest of step 2 in §4.
- **No connection secrets in S1.** Mail checks wait for the connections work, where the tool picks the account.
- **Two answers: nothing new, or text** (up to 16,000 characters). It never calls a model and never acts. Output
  whose SHA-256 equals `Digest`, or that is exactly `[SILENT]`, is nothing new: Hermes's monitor gate.
- **Deferred:** `followup` (with connections: its send keyed by the **job**, one authorization, one send, ever, the
  intent recorded before sending) and `new_mail` (M3).

## 6. Limits, failures and the switch

- **Floor: 5 minutes** between runs (the cron's shortest gap over a week). **Decided (Jeff, 2026-11-16).** It covers
  every enabled Hermes job (the fastest is 10 minutes); the 1-minute Jibo watcher is off.
- **Budget: a per-job cap**, in config for S1: 100,000 tokens per owner's day, shown as "tokens today". At the cap
  the run is `over-budget`: no model, the digest stays, one notice a day. Each run reads the shared Briefs & alerts
  history until compaction, so measure before trusting the default. **Decided (Jeff, 2026-11-16):** the per-job cap
  only; a per-owner cap waits for a week of real numbers.
- **Quiet hours hold notifications, not runs** (main §8); night cards are §7.
- **Missed runs after downtime** run once at the next tick; the next time is strictly after now, and 100 jobs a tick
  bound a restart. **Overlap:** one run of a job at a time (`Run`); a thread's turns already queue.
- **The cron is the retry.** A failed recurring run just runs at its next time. Only **the job's own faults** raise
  `FaultStreak` (five in a row pause it): a 4xx, a redirect loop, a refused address or non-text content, a script
  exit or timeout, a missing target, an owner who has gone. **Source down** (a connection failure, timeout or 5xx of
  someone else's site) is nothing new for the digest and counts toward the outage notice; so do provider and
  database faults. A one-shot has one ladder (5 min, 30 min, 2 h): each retry is a new attempt with its own `RunId`
  (so its trigger and turn ids are new) and the original `DueAt` kept for "ran late". After the last, a reminder
  posts its instruction as written ("I couldn't reach the model; here it is as you set it").
- **One notice per owner per outage**, not per job ("3 jobs couldn't run: the model was unreachable"; "the price
  page has been unreachable since 09:40"), then one "working again". The Jobs page shows the state throughout.
- **The switch.** Per job, pause. The org's `JobsPaused` (admin only) is checked by the tick, `RunJob` and "run
  now"; a running turn finishes its current step, as an archived room's turn does.
- **The Briefs & alerts stream** grows ~two messages a run; no rule yet (compaction bounds the prompt).

## 7. Night cards: urgency, and a job's approval mode

A job's turn that hits a card parks (24 hours, then it expires), and the owner may be asleep.

**(A) Urgency is declared, never inferred. Decided (Jeff, 2026-11-16).** It is the job's `Notify` (`none`, `normal`
or `urgent`), set by the owner on the create or edit card (S2 adds the field; S1 has no push, so every run and card
simply waits in the owner's private chat). A card raised by a job's turn inherits that job's `Notify`: `urgent`
pushes through quiet hours, `normal` waits for morning and is shown in the private chat meanwhile. The model can
never raise urgency: a tool argument, reply or page can't, or a web page could talk it into waking the owner at 3am.
Failure notices (§6) are always `normal`: a broken job is not a 3am emergency.

**(B) A job's approval mode, `ask` (default) or `yolo`.** Yolo is an approval mode a job or a person's chat holds;
the rules and floors are in `2026-11-16-approval-modes-design.md`. Job-specific parts only:
- **Set on the Jobs page, never by the model**: `PUT /api/jobs/{id}/approval-mode`, ~~with a passkey step-up (new:
  `origin/dev` uses passkeys only to sign in)~~ (**Decided (Jeff, 2026-11-18): "Yolo no passkey"**) and the acknowledgement in approval modes §2, which names what yolo
  can do, tools gained later included. `job_manage` has no mode argument. A yolo badge shows on the page and posts.
- **Read live from the `Job` at each call**, unlike the speaker. A paused or deleted job reads Ask; an update to its
  instruction, check or agent returns it to Ask. ~~**Decided (Jeff, 2026-11-16):** jobs keep the step-up~~ (superseded: **Decided (Jeff, 2026-11-18): "Yolo no passkey"**), and tools
  the agent gains later are covered (the page shows the current tool list; approval modes §5).
- **A floor card stops the job** until answered (§4): the Jobs page shows "waiting for you since 02:10", the card's
  `RequestedAt` from the thread's pending approvals. Built first thing in S2; S1's done-when jobs need no writes.

**(C) "If it needs me and I'm not there": `OnCard` = `wait` (default) or `skip`. Decided (default; Jeff can
override).** Hermes's unattended default is deny: "`deny` blocks the command (the agent must find another path)".
With `skip`, a card the job's turn would raise (one yolo doesn't cover) is declined at once, not parked: one more
refusal at the top of the existing chain, beside `SentAway`, answered with the existing declined result ("Jeff isn't
here, so this wasn't done; carry on without it and say what you skipped"), and the turn moves on
(`ToolReplies.MoveOnAsync`). The post lists what was skipped. It only narrows, so it is set on the create/edit card
with no step-up. S1.

## 8. UI and API (outline)

**The Jobs page** (per person, agent filter): a row per job with name, agent, schedule in words, next run, last run
(time, lateness, outcome, link), tokens today, and a state pill (on, paused, failing, waiting for you since 02:10,
over budget, done, yolo); actions pause/resume, run now, edit in chat, approvals mode, delete.

**The API** (Wolverine.HTTP, one endpoint per file; create and update only through chat and the card): `GET
/api/jobs` (the rows hold what the page shows, not the script text), `POST /api/jobs/{id}/pause`, `POST
/api/jobs/{id}/resume` (recomputes from now, no backfill, as Wolverine's own resume), `POST /api/jobs/{id}/run`
(`RunId = Hash(job, "manual", requestedAt)`, refused while running), `PUT /api/jobs/{id}/approval-mode` (§7; ~~step-up~~, none: Decided 2026-11-18), `DELETE /api/jobs/{id}`, and `PUT /api/admin/jobs-paused`.

## 9. Acceptance scenarios

1. **Weekly summary, Monday 8:00 in the owner's zone.** In Jeff's private chat the agent offers it, or he asks. The
   card: "Weekly summary: Mondays at 8:00 (America/New_York). Next: Nov 23, Nov 30, Dec 7. Posts in Briefs & alerts.
   Up to 100,000 tokens a day." Approving creates `Cron("0 8 * * 1")` in his zone. At 13:00 UTC the tick claims it;
   the turn runs as Jeff, alone in the audience, and the summary lands in Briefs & alerts. After daylight saving it
   still runs at 8:00 local. Down from 7:50 to 9:40, it runs once at 9:41, "ran 1 h 41 min late".
2. **Vendor follow-up in 3 days if no reply** (S4): `schedule_followup`'s card creates a one-shot job whose
   `followup` check reads the thread structurally and sends the approved text once, keyed by the job, if no reply.
3. **A 10-minute check with the cheap gate** (S1, no secrets). `Cron("*/10 7-22 * * *")`; the check fetches a public
   advisory feed or product page, and a short script (shown in full on the card) reduces it to the lines that
   matter; the instruction is "Tell me only what changed and matters". The same hash is nothing new: no post, zero
   tokens, "nothing new · 09:40". A change wakes the model through `job_check` (links unseen); a failed run leaves
   it for 09:50; a site outage is "source down".
4. **A one-shot reminder.** "Remind me to defrost the ham on the 24th at 7am" becomes `Once(2026-11-24T07:00,
   America/New_York)`. At 07:00 the turn posts it and the job is `done`. If the model is down, the instruction is
   posted as written after the ladder; a lost run message is closed by the lease and the next attempt runs. In S1
   Jeff sees it only when he opens the app: **it becomes a real reminder with Telegram in S2.**
5. **The skills reviewer: the same handler shape, not the same mechanism. Decided (Jeff, 2026-11-16).** It stays
   Task 10's durable delayed `ReviewSkills`, checking on arrival and claiming one document; it is not a Job.

## 10. Milestones

- **S1 is a build slice, not M2 (web only):** `Job`, `JobsTick`, `RunJob`, `JobRunEnded` and the §4 touch list;
  `jobs_list` and `job_manage` with the card, private chat only; `Once` and `Cron` with a zone, posting to Briefs &
  alerts; the fetch-then-script check (`RunCheck`, `FetchAsync`, a sandbox scratch run) and output posts; the
  per-job cap, floor, run lease, catch-up-once and failure rules; `JobsPaused` and the Jobs page. **Done when**
  scenario 1, a one-shot that posts and scenario 3 run live for Jeff, and the leak, speaker and authority suites
  cover a job turn. **What S1 can replace from Hermes, by kind:** watchers that read public web pages with no login
  (price, shipping-status and advisory/CVE watches) and model briefs that need no connection. **Not yet:** mail
  sweeps and inbox polls, anything needing a token (issue-tracker watch), and host maintenance scripts (backups,
  memory reconciliation), which are not jobs.
- **S2, built next with nothing queued between:** a job's yolo mode (§7; no passkey, Decided 2026-11-18), Telegram, quiet
  hours on `Person` (default 21:00–07:00), `Notify` (§7), and one shadowed Hermes web watcher matching for three
  days. **S1 + S2 meet roadmap M2** ("a reminder reaches the right person on Telegram, outside quiet hours only,
  exactly once; and one shadowed Hermes job has matched for three days").
- **S3, shared-room targets:** `Target`; audience = room members; the card goes to the owner's private chat
  (connections addition 6); a job message starts a turn for the job's agent only. **S4:** `followup`, `new_mail`.
- **Deferred:** `Ends`; a per-job model override; a digest batcher; a form editor; cadences under 5 minutes; more
  than one node; jobs created by jobs; "pause all my jobs"; an admin job list; a per-owner token cap; a
  review-before-post hold for shared-room jobs (Claude Tag's), with S3.

## 11. What can we delete?

Our own agent, timer or overlap guard; per-job Wolverine schedules and self-rescheduling chains; Hermes's hourly
gate, lock files, ticker and `deliveries.db`; `followup`, `new_mail` and a check's "finish" answer from S1; the
backoff formula and a second retry ladder (the cron is the retry); `MadeInCleanTurn` (a refusal on `ReadOutside`
replaces it); S1-unused `Notify`, `Ends`, `Target`, `late`, `skipped-busy`; `GET /api/jobs/{id}`, the admin list,
"pause all my jobs", a run-history table, "always allow" for job changes, a yolo switch on the job card; the stored
script hash and its mismatch card; the `job_check` per-provider proof; "the owner's sandbox" for checks; and "a
failed fetch is the job's own fault".
