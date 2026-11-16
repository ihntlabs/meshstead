# Review 1: scheduled jobs (M2 design)

Spec: `docs/superpowers/specs/2026-11-16-scheduling-design.md` at 5f13799 (branch `docs/scheduling-design`, cut from `origin/dev` 3c314fc).
Reviewer: Fable, 2026-11-16. Review only: nothing in the worktree was changed.

**Verdict.** The core choice is right and should stay: one static one-minute tick over `Job` documents that hold their own `NextRunAt`. It already uses Wolverine's agent machinery (see "Does the tick use the framework's machinery?"). The spec is not ready to plan from yet: 2 Critical, 10 Important and 9 Minor findings. Most of the Important ones go away by deleting things rather than adding them.

The spec never uses the word "household". Its length (251 lines) meets the brief.

## What I checked, and what I could not

| Claim in the spec | Result | Source |
|---|---|---|
| Recurring schedules are fixed at startup; runtime control is only pause, resume, trigger | Confirmed | Wolverine 6.64.0 XML docs (`IRecurringScheduleControl`: "the only runtime-mutable state the feature has (schedule definitions stay code-first)"); wolverinefx.net/guide/messaging/recurring.md; the recurring-schedules skill |
| A self-rescheduling chain "dies permanently the first time its envelope is discarded" | Confirmed | The docs page (it says "self-perpetuating message that schedules its own successor"); XML docs ("whose chain dies forever"); both skills |
| The first static schedule provisions `wolverine_recurring_messages` | Confirmed | XML docs (`DurabilitySettings.EnableRecurringMessages`), docs page, skill |
| It sets the dedup mode to `CompareByHash` | Confirmed by the two skills only. The docs page I fetched does not use the term | It also provisions a second table, `wolverine_deduplication_hashed`, which the spec does not name |
| The dedup change affects other messages | Not so, and the spec does not claim it. Dedup applies only to the cron message types' handler chains; the hash is of the id, not the body | Docs page; dedup skill |
| A cadence under 15 minutes runs on a timer agent; under `Solo` the node starts it itself; missed ticks are skipped | Confirmed | Skill's durability table; docs page; `Program.cs:252` sets `DurabilityMode.Solo` |
| Occurrence dedup id `{name}:{occurrenceUtc}` | Confirmed | Skill, docs page |
| Cronos 0.11 is already a Wolverine dependency | Confirmed | `wolverinefx` 6.64.0 nuspec |
| `TurnContextBuilder.Build` refuses a non-person trigger | Confirmed | `TurnContextBuilder.cs:16-17` on `origin/dev` |
| `InitiatedBy` is hard-coded to `Person` at `TurnLoader.cs:124`, `ApprovalHandlers.cs:279`, `ToolMessages.cs:14` | Confirmed, with one more: `TurnContextBuilder.cs:35`. Line 124 is `NoticeContextAsync`, not the main load | `git grep` on `origin/dev` |
| Spans carry ids only, via `Audit(x => x.ThreadId)` | Confirmed | `Program.cs:280-284` |
| A private room is exactly one person and one agent | Confirmed | `Workspaces.TryOfRoom` |
| The Hermes VM job counts (23 jobs, 19 on, and so on) | Not checked. I did not read the VM | — |
| `SkipWhileRunning()` behaviour (recommended below) | Read in the 6.64.0 XML docs only; not run | — |
| How fast a custom `IAgentFamily` picks up an agent added at run time | Could not confirm. The leader-election tutorial does not say | — |

## Critical

### C1. A lost run of a one-shot job is silent forever
**Where:** §4 step 1 ("If `Run` is still set when the job comes due again…"), §2 `NextRunAt` ("null for a one-shot").

**Scenario.** Jeff sets "remind me to defrost the ham on the 24th at 7am". At 07:00 the tick claims the job: `Run` is set and `NextRunAt` becomes null. `RunJob` is then lost (dead-lettered after the sandbox or database is down for longer than the retries, or its thread is deleted before the turn settles, so `JobRunEnded` never comes). A stuck run is only looked at "when the job comes due again", and a one-shot never comes due again. The job sits with `Run` set, no post, no failure notice, no retry. The one-shot's three retries in §6 have nothing to start them. A weekly job has the same hole for seven days.

This is the exact failure the brief forbids ("a failed job must be visible, not silent").

**Fix.** Give the run a deadline that does not depend on the schedule. `Run` gets `ClaimedAt`; the tick's query is "`NextRunAt` due, **or** `Run.ClaimedAt` older than the run lease". One rule then closes every stuck run: recurring or one-shot, lost message or erased turn. Add a test: `a_one_shot_whose_run_message_is_lost_is_shown_as_failed_and_tried_again`.

### C2. The `script` check runs a file the agent can rewrite, unattended, with no card for its content
**Where:** §5 ("`script` runs a script from the owner's workspace in the owner's sandbox… It runs as the owner (their sandbox, connections, per-run secrets)"), §3 (the card's Reason lists name, schedule, what it does, where output lands, budget), scenario 3.

**Scenario.** Jeff approves a card for a job with `Check = script("mail-digest.sh")`. The card names the file; it does not show or pin what is in it. The script lives in the person-and-agent workspace (`Workspaces.For`), which the agent writes to in any ordinary turn. Days later a turn that has read a web page or a mail is steered into editing `mail-digest.sh`. From the next run it executes every ten minutes, as Jeff, with his mail connection minted into the process, and no card. With no instruction, its output is posted with no model in the loop at all.

That is a path around the approval card, and around connections floor 3 ("a connection is used only in its owner's turns unless the owner approves that specific use on a card"). A check is not a turn. The earlier connections design required exactly this protection ("approved scripts by content hash; a changed script asks again"); the simplification deferred sandbox credentials altogether ("Sandbox scripts get it later").

A second problem with the same cause: deleting a chat in the owner's private room clears that workspace (`Workspaces.OfRoom`), so the script can vanish under a live job.

**Fix.** Keep it small:
- The card shows the script's text (or its first lines and size) and the job stores its SHA-256. A run whose script hash differs does not run: the job goes to "waiting for you" with a card showing the change.
- No connection secrets reach a script in S1. Mail checks wait for the code-level `mail_check`/`new_mail` check, where the tool picks the account.
- Say where the script is kept so a chat delete cannot remove it, or copy it into the job at approval.

## Important

### I1. The cheap gate can swallow a change for good
**Where:** §5 "The digest rule is shared", §4 step 2, §6 Budget ("the check still runs but the model isn't called").

**Scenario.** The 09:40 mail check sees new mail; the hash differs. The spec does not say when `CheckState` is written. If it is written when the check runs, then any of these loses the mail: the model call fails; the job is over budget; `RunJob` is redelivered after a crash between the check and the trigger post. The 09:50 run sees the same hash, answers "nothing new", and the page says all is well.

**Fix.** One sentence in §5: `CheckState` advances only when the run ends as `posted` or as a deliberate `[SILENT]`, in `JobRunEnded`. A failed, over-budget or interrupted run leaves the old digest, so the next run sees the change again. Test: `a_change_seen_by_a_run_that_failed_is_seen_again_by_the_next`.

### I2. Three ways to get two runs of one job at once
**Where:** §4 steps 1, 2 and 4; §6 Overlap.

1. **A slow check.** A script runs for six minutes on a five-minute job. The tick finds `Run` set and "no turn at all", calls it a lost message, records a failure and claims again. The first `RunJob` is already past its on-arrival check, finishes, posts its trigger and starts a turn. Two runs overlap.
2. **`JobRunEnded` for an old run.** §4 step 4 "clears `Run`" without saying it must match. Pause, resume, then a new claim: the old turn's end clears the new run's lock, and a third run can start.
3. **Pause or edit while a turn waits for approval.** If these clear `Run` (the spec implies so: "a different `Run.RunId` (an edit or pause since)"), the next occurrence starts a second turn and a second card while the first still waits.

**Fix.**
- The check has a hard timeout shorter than the run lease from C1 (say 2 minutes), and "no turn" counts as lost only after the lease.
- `RunJob` re-reads the job and compares `RunId` in the same commit that posts the trigger.
- `JobRunEnded` does nothing unless its `RunId` is the current one.
- Pause and edit do not clear `Run`. The in-flight run finishes or is stopped; the lock goes when it ends.
- "Run now" answers "already running" when `Run` is set.

### I3. The check's output has no path through the outside-content rules, and the instruction's links ask every run
**Where:** §4 step 2 ("attached as untrusted data (like a tool result…)"), step 3 ("outside-content… rules are unchanged").

The rules are not "unchanged", because they hang off tool results in the turn's steps, and the check's output is not one:
- `ReadOutside` (no skill saved after outside content) is set from tools with `BringsOutsideContent`. Mail headers arriving through a check set nothing, so a job turn steered by a subject line may save a skill.
- Source tags and `ReadPrivate` come from steps too.
- `UrlProvenance.Sources` counts links only in `AuthorKind.Person` messages. Two effects: links in check output are correctly unseen, but links in the owner-approved instruction are also unseen. "Check https://status.example.com each morning" raises a `web_fetch` card on every run. The job then waits for Jeff every day, which defeats it.

**Fix.** Record the check's output as the turn's first step: a synthetic `job_check` call result, with `BringsOutsideContent` on and `ProvidesAddresses` off. Every existing rule then applies with no new code path. Separately, count links in the job's approved instruction as seen (the owner confirmed them on the card). Tests: `a_job_turn_that_read_check_output_saves_no_skill`; `a_link_in_the_approved_instruction_is_fetched_without_a_card_and_one_in_check_output_is_not`.

### I4. `MadeInCleanTurn` leans on a concept the owner cut
**Where:** §2 last row; §4 step 3 ("a job turn is never clean, N-1").

The connections simplification (adopted by Jeff, 2026-11-15) lists "the clean-turn derivation (C-1, N-1 to N-3)" under **Cut**. There is no clean-turn machinery on `origin/dev`, so this field would bring it back.

The risk behind it is real: a stored instruction replays unattended with the owner's standing rules, so a job proposed by a turn that has read a web page is a durable injection. `origin/dev` already has the one flag needed (`ReadOutside`, skills Ruling 25).

**Fix.** Delete `MadeInCleanTurn`. `job_manage` `create` and `update` are refused in a turn where `ReadOutside` is set, with the sentence skills use ("start a fresh message to set this up"). One existing primitive, no new field, no new card wording.

### I5. Job tools in a shared room show a person's jobs to the room
**Where:** §3 (`jobs_list`, `job_manage`, the card).

**Scenario.** In a room with Amanda, Jeff asks "what do I have scheduled?". `jobs_list` returns his job names and instructions into a turn whose audience is the room. Or he creates a job there: the card's Reason, with the full instruction, is shown in the room (only he may approve it, but everyone reads it).

**Fix.** In S1 the two tools are offered only in the owner's private chat with the agent; elsewhere they answer "ask me in our private chat". This matches connections' private-chat-only rule and removes a visibility case to test. Revisit with S3.

### I6. The failure policy punishes provider outages and floods the chat
**Where:** §6 Backoff, "A visible failure".

**Scenario.** The model provider is down from 02:00 to 04:00. All of Jeff's 18 jobs fail. Each posts "first failure". The frequent ones reach five failures (about 75 minutes with the backoff) and pause themselves. At 07:00 Jeff finds 18 to 40 notices and several paused jobs to resume by hand, for a fault that was never theirs. That is how people learn to ignore notices.

There are also two retry ladders (recurring: 5 min × 2^n capped at 6 hours; one-shot: 5 min, 30 min, 2 h), plus a streak, plus three notice kinds.

**Fix.** Split by whose fault it is, and let the cron be the retry:
- A recurring job that fails simply runs at its next time. No backoff formula.
- A fault that is the job's own (script exits nonzero, target gone, owner not in room) raises the streak; five in a row pause it. A provider or database fault does not count.
- One notice per owner per outage ("3 jobs couldn't run: the model was unreachable"), not one per job. "Working again" likewise.
- Keep the one-shot fallback (post the reminder as written): it is the best line in §6. One retry ladder is enough; the turn already retries transient provider faults.

### I7. The follow-up send can go out twice, and `followup` stretches "check" past its meaning
**Where:** §5 ("The one kind of act a check does…", "*finish* with a sentence"), scenario 2 ("the send record keyed by `RunId`"), §7 (`RunId = Hash(job, "manual", requestedAt)`).

**Scenario.** The follow-up sends, then the process dies before "finished" is recorded. The one-shot's retry has a new due time, so a new `RunId`, so a new send record: the vendor gets the mail twice. "Run now" plus the scheduled run does the same.

Also, a "check" that sends mail is no longer a gate. The third answer (*finish*) exists only for this.

**Fix.** Key the send by the job (one authorization, one send, ever), and record the intent before sending so a crash yields "may have sent, not retried" rather than a second mail. In this spec, reduce `followup` to a deferred note designed with connections; a check then has two answers (nothing new, or text) and never acts.

### I8. S1's "done when" rests on things that are not there
**Where:** §9 S1, scenarios 3 and 4, roadmap M2.

- **Scenario 3** needs "Jeff's mail connection minted for the run" into a sandbox script. Connections release 1 is not on `origin/dev`, and sandbox credentials are deferred. S1 cannot run it live.
- **Scenario 4** (a 7am reminder) lands in a web chat. With no push, Jeff sees it when he next opens the app. That is not a usable reminder.
- **Roadmap M2** is done when "a reminder reaches the right person on Telegram, outside quiet hours only, exactly once; and one shadowed Hermes job has matched for three days". The spec puts shadow mode in S4, after mail.

**Fix.** S1's done-when: scenario 1, a one-shot that posts, and a gated script job with no secrets (for example Hermes's CVE or price watch), all live. Say plainly that reminders become useful in S2. Move "shadow one Hermes script job" into S2 so S1 + S2 equals roadmap M2. See question 5.

### I9. `AuthorKind.Job` and a real `InitiatedBy` touch more than the spec lists
**Where:** §4 "What must become real".

Not named in the spec, all on `origin/dev`:
- `TurnContextWire` (`ToolMessages.cs:8-15`) has no `InitiatedBy` field. The tools side rebuilds the context from the wire, so "stored on `TurnRecord` and read back" does not reach it. `ConnectionResolver` runs there.
- `PromptBuilder.cs:163-168`: a non-person, non-own message falls to the default branch and is shown to the model as `[<job id>] text`. `:302` treats any non-person message as breaking a window.
- `UrlProvenance.cs:38` (see I3).
- `Compaction.cs:126` and `CompactThreadHandler.cs:201` decide by `AuthorKind.Person`.
- `PromptHistory.cs:33`, `ConversationThread.cs:146` (drift counts; a job id falls into the agent branch), `AuthorNames.cs:22`, `HubTurnNotifier.cs:135/152`.
- Skills Task 10's reviewer transcript marks `(person)`, `(guest)`, `(left)`, `(agent)`; a job message needs a mark and must never count as a person's correction.
- Group addressing: a job message in a shared room must start a turn for the job's agent only.
- `TurnRecord.Speaker` is documented as "the person whose message the turn answers".

**Fix.** Add the list to §4, and one rule: the speaker and `InitiatedBy` are stored on the turn when it starts and read from there, never re-derived from the `Job` document (which may have been edited or deleted since). Test each site with a job-authored message.

### I10. The admin list shows private things through the job's name
**Where:** §3 "Admins see every job… but not its instruction or output".

The name is free text the model or owner wrote: "Follow up with support@vendor: Nov 19" (the spec's own example), or a medical reminder. Hiding the instruction while showing the name protects little. See question 3 for the fix (drop the admin list from S1).

## Minor

- **M1. §1 names one new table; there are two.** Add `wolverine_deduplication_hashed`.
- **M2. §4 step 2 "Then it sends `RunTurn`".** The trigger post and `RunTurn` must leave in one commit (as `PostMessage` cascades), or a redelivery that "finds its trigger message and posts nothing" also starts no turn.
- **M3. The kill switch only stops claiming.** Up to 100 `RunJob`s already published still run. `RunJob` and "run now" should check `JobsPaused` on arrival.
- **M4. Budget is underspecified.** Which tokens (input, output, cached)? Whose day (the owner's zone)? Where does an admin set the default (no endpoint is listed; use config in S1)? And one shared Briefs & alerts thread means every run reads every job's earlier output until compaction, so a 10-minute job can spend its 100k by mid-morning. Measure before fixing the defaults.
- **M5. "An owner who leaves the org takes their jobs with them."** There is no person-removal handler on `origin/dev` to hang this on. Simpler: `RunJob` checks on arrival that the owner is still in the org, and pauses otherwise.
- **M6. The chip "Scheduled · <name>" resolves the name from the job id.** A finished one-shot is deleted after 7 days, so old posts lose their name. Put the name in the message.
- **M7. Tracing.** Approval resumes start from an HTTP request hours later, so the trace from `RunJob` breaks. Put `job.id` on the turn's spans when the turn was started by a job.
- **M8. Nothing bounds the Briefs & alerts stream.** A busy job adds two messages a run. Point at the event-retention design and say what the rule is, even if it is "none yet".
- **M9. Who may own a job.** Say members and admins, not guests (a guest's job would spend tokens unattended).

## The `CheckConnection` sweep (asked to judge)

Right in principle, not needed now. A sweep over documents is the correct shape for "refresh a token untouched for 24 hours", for the same reason as the job tick. But:
- There is no `CheckConnection` on `origin/dev`. Release 1 is Fastmail with an app password, which has no token to refresh. This belongs to Google OAuth (release 2 or later).
- The connections design that defines the chain is now "archived reference".
- A daily cron is the wrong cadence: the framework never back-fills, so a server that is down at that minute skips the whole day. Run it hourly, or from the same tick, and let "untouched for 24 hours" on the document decide.

Keep it as a one-line note in §1 and remove it from §10's delete list (there is nothing to delete yet).

## Does the tick use the framework's machinery? (Jeff: "Wolverine has IAgentFamily and such")

**Short answer: yes, already, and the spec should say so. Keep option (a), with one framework switch added. Do not hand-write an agent.**

What the docs say (leader-election tutorial, recurring page, exclusive-node page, 6.64.0 XML docs):
- `IAgent` is "a constantly running background process"; `IAgentFamily` assigns "sticky" agents to nodes; `SingularAgent` runs on exactly one node.
- `opts.Schedules.ScheduleRecurring` is built on exactly these. A schedule under the 15-minute `TimerThreshold` runs on its own timer agent, `wolverine-recurring-timer:///JobsTick`, from Wolverine's own `RecurringTimerAgentFamily`. It is on one node at a time. In a cluster the leader places it and moves it on node loss; under `Solo` (ours) the node starts it itself.
- Missed occurrences are skipped, never back-filled. So catch-up-once must live in our sweep, and it does: the documents hold `NextRunAt`, and the first tick after a restart sees every overdue job.

| Option | Solo today | More than one node later | Cost |
|---|---|---|---|
| **(a) Static one-minute schedule + document sweep (the spec)** | Works. One agent, started by the node | One tick per minute cluster-wide; the dedup id collapses a handover double; the version check on `Job` covers the rest | One registration line. Two framework tables |
| (b) Our own `SingularAgent` with a timer loop | Works | One node | We re-write what (a) gives: the timer, the dedup id, the occurrence span, pause/resume/trigger, the CritterWatch listing. More code, nothing gained |
| (c) An `IAgentFamily` with `job://{id}` per job (or per owner) | Each job is a live in-memory agent with its own timer | The framework places one runner per job and shows health per job | A large concept. The next-run time must still live in the document for catch-up, so the sweep logic is not removed, only spread out. One runner per job is already guaranteed by the `Run` claim. Agents are meant for long-running sticky work, not thousands of records created in chat. I could not confirm how quickly a family picks up an agent added at run time |
| (d) `IRecurringScheduleControl`; exclusive-node listeners | Control comes free with (a): an operator can pause or trigger `JobsTick` | Same | Exclusive-node listeners are **not supported on local queues** (the docs say it throws `NotSupportedException`), and the `jobs` queue is local. The control is per service, and `JobsPaused` is per org, so it cannot replace the product's switch |

**Does the one-minute timer agent break "no concurrent sweeps"?** Not across nodes: the agent is on one node at a time. Within a node, yes, slightly: the default overlap policy is `Allow`, so a tick that takes over a minute overlaps the next. The spec's version check makes that safe. The framework also has a switch for it in 6.64.0: `.SkipWhileRunning()` (the agent invokes the occurrence, waits, and skips any that come due meanwhile). That fits a tick whose state is all in documents.

**Recommended change to the spec (three lines in §1):**
1. Say that `JobsTick` runs on Wolverine's recurring timer agent, which is the framework's `IAgentFamily` machinery, and that we write no agent of our own.
2. Register it with `.SkipWhileRunning()`, after confirming its behaviour in a test (I read it in the XML docs only). Keep the version check for the handover window.
3. Name both tables, and note that operators get pause, resume and trigger of the tick through `IRecurringScheduleControl` for free.

The two claims asked about: "a self-rescheduling handler dies when its envelope is discarded" is right (docs page, XML docs, skills). "The first static schedule creates `wolverine_recurring_messages` and changes the dedup mode" is right, with the second table missing and the `CompareByHash` detail confirmed in the skills only.

## What can we delete?

1. **`followup` and `new_mail` from this spec, and the *finish* answer.** S1 has one check. `Check = { Name, Args }` with a dictionary of one is `Script: path`; add the name when a second check exists.
2. **`MadeInCleanTurn`** (I4). Replaced by a refusal on the existing `ReadOutside` flag.
3. **The backoff formula and the second retry ladder** (I6). The cron is the retry.
4. **The admin job list, admin pause/delete of single jobs, and "by <admin> for <owner>" notices.** S1 keeps the org kill switch and the existing usage page. That removes `GET /api/admin/jobs` and the name-privacy question.
5. **`GET /api/jobs/{id}`.** The list row holds everything the page shows. With item 4, eight endpoints become six.
6. **`Notify`, `Ends` and non-default `Target` from the S1 record.** Each arrives with the slice that uses it (S2, later, S3). The S1 record is then about 12 fields.
7. **The `Outcome` values `late` and `skipped-busy` as outcomes.** "Late" is a fact about a run that also posted or failed (keep `DueAt` and `RanAt`; the page can say "ran 1 h 42 min late"). Six values become four.
8. **"Pause all my jobs".** The page has pause per row; add the bulk switch when someone has enough jobs to want it.
9. **The per-owner budget, if Jeff agrees** (question 2). One cap per job plus the org switch is one number to explain. The brief asks for both, so this is his call.
10. **The `CheckConnection` line in §10.** Nothing exists to delete.

## The planner's five questions

1. **The skills reviewer stays a delayed message, not a Job: agree.** Its time is relative to an event, it has no owner, prompt or post, and Task 10 already checks on arrival and claims a document. Making it a Job would add a second kind of job (ownerless, invisible). The brief's "do not build two" is met: there is one cadence mechanism (the tick) and one delay mechanism (delayed messages), each used for what the Wolverine docs say it is for. One wording fix: scenario 5 says "on the same mechanism"; it is the same handler shape, not the same mechanism.

2. **Defaults (5-minute floor, 100k tokens a day per job, 400k per owner): floor yes; budgets unproven.** Five minutes covers every Hermes job (the fastest is the 10-minute inbox poll). The token numbers are guesses until one real job has run for a week: with every job sharing one Briefs & alerts thread, a single woken run may read tens of thousands of tokens (M4). 400k is also only four jobs at their cap, against 18 to port. Suggest: ship the per-job cap as config, show "tokens today" on the page from day one, and set the owner cap (or drop it) after a week of numbers. Whatever the cap, an over-budget run must not advance the digest (I1).

3. **Admins see only names and states: go further for S1, and drop the list.** A name is as private as an instruction (I10), and others' privacy is one of the two floors the owner keeps. An admin's real needs are "stop everything" and "who is spending": the org switch and the usage page cover both. If a per-job admin view is wanted later, show owner, agent, schedule, state and tokens, with no name, and tell owners on the card what an admin can see.

4. **Quiet hours hold notifications, not runs: agree.** It matches main §8 ("enforced by the delivery layer"), keeps the run on time so a morning brief is ready, and adds no rule in S1. Two notes for S2: an approval card raised by a night run is an interrupt-tier item per the roadmap, so say whether it waits for morning (I think it should, unless `urgent`); and a catch-up run after downtime may land inside quiet hours, which the same rule already handles.

5. **Web-only S1: acceptable as a build slice, not as "M2".** It proves the hard parts (the tick, the claim, job turns, the card) where they can be watched. But it is honest only if the spec says that a reminder nobody is pushed is not yet a reminder, and that roadmap M2 is met at S1 + S2 with one shadowed Hermes job moved into S2 (I8). S2 should be the very next thing built, with nothing queued between.
