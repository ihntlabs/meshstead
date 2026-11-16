# Meshstead: scheduled jobs (M2 design)

Status: proposal, 2026-11-16, for Jeff. Docs only. Checked against `origin/dev` 3c314fc. Reads with the main
design §8 ("Where job output lands", "Jobs are visible and editable"), roadmap M2, the connections step back
(`2026-11-15-connections-simplification.md`) and skills plan Task 10. Every call not marked **Jeff** is
*Claude's call*.

**Why now.** A lot is waiting on it: an agent that notices things without being asked ("a weekly summary is a
nice idea until you remember I will never think of it on a Monday"), Jules's cron jobs, mailbox checks, the
vendor follow-up, connection token refresh. The Hermes VM has 23 jobs in `~/.hermes/cron/jobs.json` (19 on;
read for shape only). 20 are cron, 3 are intervals, 1 is one-shot. 10 run a script with no model. 6 are gated by
a monitor script that keeps an output hash. 7 override the model. 2 are morning jobs that run every hour and
use a gate to hit 7am Eastern, a workaround for missing time zones.

## 1. One primitive, grounded in Wolverine's docs

Wolverine gives two ways to run something later. Each fits one job here, and neither fits both.
- **Recurring schedules are static.** They are registered at startup (`opts.Schedules.ScheduleRecurring`), and
  "schedule *definitions* stay code-first". Runtime control covers only pause, resume and trigger
  (wolverinefx.net/guide/messaging/recurring). A schedule belongs to the service, not to a tenant or a record.
  So a per-person job created in chat can't have one.
- **A handler that schedules its own successor is the pattern the docs warn against for a cadence.** It "dies
  permanently the first time its envelope is discarded". The `wolverine-messaging-recurring-schedules` skill
  says the same: "one lost link ends the chain, silently and permanently". A dead-lettered `RunJob` after a
  long database outage is that lost link. "Silent" is exactly what a job must never be.
- **What fits:** one static schedule, `JobsTick`, once a minute, reading `Job` documents that hold their own
  `NextRunAt`. The next time lives in the document, not in a message, so a lost tick costs one minute and never
  ends a job. The occurrence dedup id `{name}:{occurrenceUtc}` makes one tick one handling. A cadence under 15
  minutes runs on a timer agent, which under `DurabilityMode.Solo` (ours) the node starts itself and which fires
  on time. Missed ticks are skipped, which is harmless because the documents remember.
- **The agent-mailbox design already made this choice** (`SweepMailboxes`, every minute, R3-I15). Connection
  refresh should too: the daily `CheckConnection` chain becomes a once-a-day sweep, so no chain anywhere can
  silently stop.
- **Delays tied to an event stay durable delayed messages, as today:** approval expiry, the turn lease, retries,
  the erase sweeps and the skills reviewer's 30 quiet minutes. The docs' table puts "one message, once, after a
  delay" there. Each such handler checks on arrival whether it still applies, and jobs copy that handler shape.
- **What adopting it changes.** The first static schedule provisions `wolverine_recurring_messages` and sets the
  dedup mode to `CompareByHash`: a schema change the plan must name. Per-job cron times come from Cronos 0.11,
  which Wolverine already depends on. `GetNextOccurrence(from, zone)` handles daylight saving.

## 2. The Job record

One Marten document, `Job`, with optimistic concurrency and an index on `(Enabled, NextRunAt)`:

| Field | Meaning |
|---|---|
| `Id`, `OrgId`, `Owner` (person), `Agent` | A job belongs to one person and one agent (main §8) |
| `Name` | Shown on the Jobs page and on each run's post: "Weekly summary" |
| `Schedule` | Either `Once(at)` or `Cron(expr)`, plus `TimeZone` (the owner's zone at creation, stored) and an optional `Ends` (a date or a run count; Hermes's "18 times") |
| `Instruction` | What the agent is asked to do each run, as the owner confirmed it. Null means the job posts its check's output without a model (Hermes's no-agent jobs) |
| `Check` | Optional `{ Name, Args }`: the cheap gate (§5) |
| `Target` | Where output lands: `null` means the owner's "Briefs & alerts" chat with that agent (created on first run). A thread id in the owner's private room, or a shared room's thread (slice 3) |
| `Notify` | `none`, `normal` or `urgent` (slice 2, with channels): log, digest and interrupt from main §8, without a digest batcher |
| `Enabled`, `State` | `on`, `paused` (by whom, why), `done` (a finished one-shot, deleted after 7 days) |
| `NextRunAt` | UTC. Computed by code only, never by the model |
| `Run` | The current run: `{ RunId, DueAt, StartedAt, TurnId }` or null. This is the overlap lock |
| `Last` | `{ DueAt, RanAt, Outcome, MessageId?, Error? }`. `Outcome` is one of `posted`, `nothing-new`, `failed`, `skipped-busy`, `over-budget`, `late`. `Error` is a fixed sentence from code, never model or tool text |
| `FailureStreak`, `CheckState` | Consecutive failed occurrences; the check's last digest and when it changed |
| `TokensToday`, `TokensDay` | Summed from `ProviderCallRecord`s of this job's turns. The budget (§6) reads these |
| `MadeInCleanTurn` | Connections N-1: a job made in a turn that is not clean is shown that way on its card and page |

No run-history table: the history is the chat the job posts in, and `Last` is enough for the page.

## 3. Who may create, change and delete

- **The owner, in plain language in chat.** The agent proposes the definition and the person confirms it on
  the existing approval card. Two tools mirror `skill_view`/`skill_manage`: `jobs_list` (the speaker's jobs with
  this agent) and `job_manage` (`create`, `update`, `pause`, `resume`, `delete`).
- **The card is the confirmation.** `job_manage`'s `ApprovalNeed` has Target `Person(speaker)`. The server
  writes its Reason from the parsed definition: name, when in words ("Mondays at 8:00, Eastern"), the next
  three run times, what it does, where output lands, and the token budget. There is **no "always allow"**:
  every create, change, resume or delete asks. **Pause asks nothing:** it narrows, so the agent pauses and tells
  the owner. A schedule that doesn't parse, or is below the floor (§6), is refused before any card, with a
  sentence the agent can act on.
- **The agent may propose a job unprompted** ("Want this every Monday?"), the "notices without being asked"
  case; it's still a card. **A job turn is not offered `job_manage`**, so a job can't make or widen jobs.
- **Admins see every job** on an admin list (owner, agent, name, schedule, state, tokens), but not its
  instruction or output. They may pause or delete any job ("by <admin> for <owner>", and the owner is told),
  and they hold the org kill switch `JobsPaused`.
- **The Jobs page** pauses, resumes, runs now and deletes. "Edit" opens the private chat with "Change the job
  'Weekly summary': " typed in; no form editor in v1.
- **Lifecycle follows the existing rules.** An owner who leaves the org takes their jobs with them (deleted). A
  deleted room deletes the jobs that target it, and an archived room pauses them (lifecycle §4). A deleted
  Briefs & alerts chat is created afresh on the next run.

## 4. How a job runs

1. **Tick** (`JobsTick`, every minute; at most 100 due jobs a tick, oldest `NextRunAt` first; skipped while
   `JobsPaused` is on). For each due job, one commit with a version check sets
   `Run = { RunId = Hash(job, dueAt), DueAt }`, sets `NextRunAt` to the next occurrence **strictly after now**
   (null for a one-shot), and publishes `RunJob(JobId, RunId)` through the outbox to a durable `jobs` queue.
   A lost version check means another tick took the job. If `Run` is still set when the job comes due again,
   the tick reads that turn's record: running or waiting for approval makes the occurrence `skipped-busy` (no
   second card piles up); settled but never closed is closed now; no turn at all (a lost `RunJob`) is a failed
   occurrence, so even a lost message shows.
2. **`RunJob` decides on arrival.** It drops the message when the job is gone, off, or has a different
   `Run.RunId` (an edit or pause since). It pauses the job, recording why, when the owner or agent is not in the
   target room or the room is archived. Otherwise it checks the budget (§6), then runs the check if there is
   one (§5), outside any transaction. "Nothing new" is recorded and closes the run, at zero tokens. Otherwise
   it posts a **trigger message** in the target thread under the thread's lock (the one write path): id
   `Hash(RunId)`, author the new `AuthorKind.Job` (author id = job id), text the job's name and instruction, with
   the check's output attached as untrusted data (like a tool result, scoped to the owner). Then it sends
   `RunTurn` for it. With no instruction, it posts the check's output and the run ends there.
3. **The turn is an ordinary turn.**
   - `Speaker` = the owner. `InitiatedBy = [Job(jobId)]`, whose root resolves to the owner, so the connections
     rule "a job P owns" holds. Audience = the target room's people now: the owner alone by default, the
     members for a shared-room job. Tools = the agent's tools minus `job_manage`.
   - Visibility, outside-content, clean-turn (a job turn is never clean, N-1) and skill rules are unchanged. A
     job in the owner's private room sees that room's skills and the agent's own. A shared-room job sees that
     room's. That is skills §4's "never a room's unless the job belongs to that room", and the moved test
     `a_room_skill_is_unseen_by_a_background_job_of_another_room` lands here.
   - Approvals use the existing card in the owner's private chat. The owner's standing rules apply because the
     speaker is the owner. An exact `[SILENT]` reply posts nothing.
4. **The end.** When `TurnWriter` settles a job's turn (beside where Task 10 schedules `ReviewSkills`), it
   publishes `JobRunEnded(JobId, RunId, outcome)` in the same outbox. That handler fills `Last`, clears `Run`,
   updates the failure streak (§6) and adds the run's tokens.

**Idempotency across restart and redelivery** comes from deterministic ids all the way down: run id, trigger
message id, turn id (`TurnIds.ForTrigger`), and the existing `ToolRun` for writes. A redelivered `RunJob` finds
its trigger message and posts nothing twice. A tick delivered twice loses its version check.

**Traceable.** `RunJob` and `JobRunEnded` spans carry `job.id` (`Audit(x => x.JobId)`, as `thread.id` is today).
The turn's spans carry `thread.id`, and the tick has Wolverine's `wolverine.recurring.occurrence` span. Spans
hold ids only, never names or instructions.

**What must become real** (today only people start turns). `TurnContextBuilder.Build` refuses any non-person
trigger; it gains the job branch (speaker = `job.Owner`, checked to be in the room). `InitiatedBy` is rebuilt as
`Person` in three places (`TurnLoader.cs:124`, `ApprovalHandlers.cs:279`, `ToolMessages.cs:14`); it must be
stored on `TurnRecord` and read back. `AuthorKind` gains `Job`, rendered as a "Scheduled · <name>" chip.
`ConnectionResolver` honours a job root. Usage counts a job's turns per job.

## 5. The cheap gate: a named check

A check is **code that decides whether to wake the model at all**: one small concept, not a plugin framework.
A job references one by name (`Check = { Name, Args }`); the names live in one dictionary in code.
- **A check gives one of three answers:** *nothing new* (zero tokens, no post); *wake* with text, up to 16,000
  characters, which the model reads as untrusted data; or *finish* with a sentence (the job ends and the owner
  is told).
- **It never calls a model.** It runs as the owner (their sandbox, connections, per-run secrets).
- **The digest rule is shared.** The check's output is hashed with SHA-256. The same hash as `CheckState`
  counts as nothing new, and so does an output of exactly `[SILENT]`. This is Hermes's monitor gate
  (`last_output_hash`).
- **The checks:** `script` (slice 1) runs a script from the owner's workspace in the owner's sandbox, and a
  nonzero exit is a failure; it ports Hermes's six monitor scripts and ten script jobs as they are. `followup`
  (with connections release 1's `schedule_followup`) is the vendor follow-up's whole job (scenario 2).
  `new_mail` (M3, with mail connections) returns new headers since its cursor.
- **The one kind of act a check does** is finish what a person approved on a card (the follow-up's send).

## 6. Limits, failures and the switches

- **Floor.** A recurring job runs at most every 5 minutes (the cron's shortest gap over a week, as Wolverine
  measures `TimerThreshold`).
- **Budget.** The defaults are 100,000 tokens a day per job and 400,000 a day per owner across their jobs. An
  admin sets the org defaults, and the card shows the job's budget. At the cap the run is `over-budget`: the
  check still runs but the model isn't called, and the owner gets one notice a day ("Weekly summary is over its
  daily budget").
- **Quiet hours hold notifications, not runs** (main §8: delivery enforces them). A run happens on time and its
  post sits in the chat. A Telegram push (slice 2) waits for the owner's quiet hours to end, unless
  `Notify = urgent`. In slice 1 there is no push, so quiet hours have nothing to hold. A job that shouldn't run
  at night says so in its cron (`*/10 7-22 * * *`).
- **Missed runs after downtime catch up once and never storm.** A job whose `NextRunAt` passed while the server
  was down runs once at the next tick, marked `late` ("due 08:00, ran 09:42"). Its next time is computed
  strictly after now, and the 100-jobs-a-tick limit bounds a restart.
- **Overlap.** One run of a job at a time (`Run` is the lock, §4); a thread's turns already queue (the claim).
- **Backoff.** A failed occurrence raises `FailureStreak`. The next run is the later of the cron's next time and
  `now + 5 min × 2^(streak−1)`, capped at 6 hours. A one-shot retries 3 times (5 min, 30 min, 2 h). A reminder
  whose turn still fails posts its instruction as written: "I couldn't reach the model; here is your reminder
  as you set it."
- **A visible failure.** The owner hears about a failure episode at most three times, so nobody learns to
  ignore it: on the **first** failure (what failed, when it tries again), **"working again"** on recovery, and
  **"paused after 5 failures"**. Each is a line from the job in Briefs & alerts, not a turn. The Jobs page
  shows the state the whole time.
- **Switches.** Each job can be paused; an owner can "pause all my jobs"; and the org has `JobsPaused` (admin
  only), which stops the tick from claiming anything. A run already in flight finishes its current step, as an
  archived room's turn does.

## 7. UI and API (outline)

- **Jobs page**, per person, with an agent filter. Each row shows the name, the agent, the schedule in words,
  the next run in the owner's zone, the last run (time, outcome, linked to its post), and tokens today against
  the budget. The state pill is one of: on, paused, failing, waiting for you, over budget, done. Row actions
  are pause or resume, run now, edit in chat, and delete. The admin view adds an owner column and the org
  switch.
- **API** (Wolverine.HTTP, one endpoint per file; create and update happen only through chat and the card):
  `GET /api/jobs` (mine), `GET /api/admin/jobs` (all, without instructions), `GET /api/jobs/{id}`,
  `POST /api/jobs/{id}/pause`, `POST /api/jobs/{id}/resume` (recomputes `NextRunAt` from now and never
  backfills, as Wolverine's own resume doesn't), `POST /api/jobs/{id}/run` (a manual run,
  `RunId = Hash(job, "manual", requestedAt)`, within the budget), `DELETE /api/jobs/{id}`, and
  `PUT /api/admin/jobs-paused` (the org kill switch).

## 8. Acceptance scenarios

1. **Weekly summary, Monday 8:00 in the owner's zone.** The agent offers it, or Jeff asks. The card reads
   "Weekly summary: Mondays at 8:00 (America/New_York). Next: Nov 23, Nov 30, Dec 7. Posts in Briefs & alerts.
   Up to 100,000 tokens a day." Approving creates `Cron("0 8 * * 1")` in his zone. At 13:00 UTC the tick claims
   it and `RunJob` posts the trigger; the turn runs as Jeff, alone in the audience, and the summary lands in
   Briefs & alerts. After daylight saving it still runs at 8:00 local (Cronos). If the server is down from 7:50
   to 9:40, it runs once at 9:41, marked late.
2. **The vendor follow-up in 3 days if no reply.** Jeff: "follow up with them in 3 days if they don't reply".
   `schedule_followup` shows its card (recipient, thread, exact text, condition). Approving it creates a
   one-shot job with `Check = followup(authorization)` and no instruction, shown on Jobs as "Follow up with
   support@vendor: Nov 19, 10:00". At the deadline the check reads the thread structurally (connections §5b),
   with no model: if they replied it finishes ("They replied; nothing sent"), otherwise it sends the approved
   text once (the send record keyed by `RunId`) and finishes ("Sent"). Deleting the job first cancels it.
3. **A 10-minute mailbox check with the cheap gate.** `Cron("*/10 7-22 * * *")`, `Check =
   script("mail-digest.sh")` (Hermes's monitor script, with Jeff's mail connection minted for the run), and the
   instruction "Triage these; tell me only what needs me". The same hash as last time is nothing new: no post,
   zero tokens, "nothing new · 09:40" on the page. New mail wakes the model with the headers as untrusted data;
   `[SILENT]` posts nothing; a needed send raises a card, and if the 09:50 run finds it still waiting, that run
   is `skipped-busy`, so no second card appears.
4. **A one-shot reminder.** "Remind me to defrost the ham on the 24th at 7am" becomes
   `Once(2026-11-24T07:00, America/New_York)` with the instruction "Remind Jeff to defrost the ham". At 07:00
   the turn posts the reminder and the job is `done`. If the model is down, the instruction is posted as
   written after the retries (§6).
5. **The skills reviewer on the same mechanism.** It stays as Task 10 designs it: a durable delayed
   `ReviewSkills(ThreadId, TurnId)`, 30 quiet minutes after a turn, deciding on arrival. That is `RunJob`'s
   handler shape (check on arrival, claim one document with a version check, nothing after the claim throws, a
   visible outcome on `SkillReview`), and its tokens are `ProviderCallRecord`s, as a job's are. It is **not a
   Job**: no owner, no prompt, no post, and its time is relative to an event, which is §1's delayed-message
   case. Task 10 needs no change; the two settle hooks sit side by side in `TurnWriter`.

## 9. Milestones

- **S1, the first usable slice (web only):** `Job`, `JobsTick`, `RunJob` and `JobRunEnded`; real `InitiatedBy`
  and `AuthorKind.Job`; `jobs_list` and `job_manage` with the card; `Once` and `Cron` with a time zone; output in
  Briefs & alerts with the owner as the only audience; the `script` check and no-model posting; budgets, the
  floor, overlap, catch-up-once, backoff and the three notices; the switches, the Jobs page and the admin list.
  **Done when** scenarios 1, 3 and 4 run live for Jeff, and the leak, speaker and authority suites cover a job
  turn: another person's or another room's records never reach it.
- **S2, delivery.** Telegram, `Notify`, and quiet hours on `Person` (default 21:00–07:00): roadmap M2's "a
  reminder reaches the right person on Telegram, outside quiet hours only, exactly once".
- **S3, shared-room targets.** Audience = the room's members; the card goes to the owner's private chat
  (connections addition 6).
- **S4, follow-ups and mail.** The `followup` check (with connections release 1), `new_mail` (M3), and shadow
  mode for Hermes jobs (cutover after three clean days).
- **Deferred, one line each:**
  - A per-job model override: make a lighter agent instead.
  - A digest batcher, a form editor, cadences under 5 minutes, and jobs created by jobs.
  - More than one node: the tick is cluster-safe, but turns' ordering isn't (README).

## 10. What can we delete?

- **A run-history table.** The chat is the history, and `Last` is the page.
- **Per-job Wolverine schedules and self-rescheduling chains**, including the daily `CheckConnection` chain,
  which becomes a sweep like the mailbox's.
- **Hermes's hourly-gate trick, lock files, ticker and `deliveries.db`.** Time-zone cron and one tick do it.
- **The digest tier's batching.** `Notify` keeps the three levels without it.
- **A separate scheduler for the reviewer.** It keeps the delayed message every other wait already uses.
- **"Always allow" for job changes.** Every create, change, resume or delete is one card.
- **A plugin API for checks.** It stays a dictionary of named checks until a fourth one is needed.
