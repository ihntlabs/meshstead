using System.Globalization;
using JasperFx.Events;
using Meshstead.Agents;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Turns;
using Wolverine;
using Wolverine.Persistence;
using Wolverine.Marten;

namespace Meshstead.Jobs;

/// <summary>
/// What a job's run decides, as pure functions of what its handler loaded and the time (skill wolverine-handlers-pure-functions): the
/// claim (<see cref="Claim"/>), the start (<see cref="Start"/>) and the end (<see cref="End"/>). Each changes the job it is given and
/// says what to store and send; none reads or writes the store. Every sentence here is one a person reads (the Jobs page, a failed
/// turn's notice): plain, saying what is true and what happens next.
/// </summary>
public static class JobRuns
{
    /// <summary>The local queue every job message runs on (Program.cs).</summary>
    public const string Queue = "jobs";

    /// <summary>The recurring schedule that sends <see cref="JobsTick"/> every minute: its name is its identity (Program.cs).</summary>
    public const string TickSchedule = "jobs-tick";

    /// <summary>The chat a person's scheduled jobs post in, with each agent: one per private room.</summary>
    public const string BriefsTitle = "Briefs & alerts";

    /// <summary>Why a job's turn stops at its next step while the org's jobs are paused (TurnLoader).</summary>
    public const string PausedReason = "Jobs are paused for everyone, so this run stopped before it finished.";

    // What a one-shot's last run says when it ends without having done its work: it has no next time, so it is done.
    private const string OnceIsDone = "A one-time job isn't run again; make a new one to run it.";

    /// <summary>
    /// What comes after a run that did not do its work, true for the job as it is: a one-shot whose time is spent is not run again, a
    /// paused job runs only once it is resumed, and any other job (a one-shot whose time is still ahead, after a run now, included) runs
    /// at its next time.
    /// </summary>
    internal static string WhatNext(Job job) =>
        IsSpent(job) ? OnceIsDone
        : job.State == JobState.Paused ? "The job is paused. It runs again once it is resumed."
        : "The job runs again at its next time.";

    /// <summary>
    /// The oldest a run may be, from the time it was first claimed, before the claim closes it whatever its turn is doing: the longest a card can
    /// wait (<paramref name="approvalLifetime"/>, the configured lifetime) and two leases, so a card's own expiry always comes first.
    /// It ends a run that the turn machinery holds and will never let go (a started turn whose runner and watchdog were both lost, a
    /// waiting turn whose backstop was lost). A turn that wakes after it posts with no run: its end is ignored. Decided (default; Jeff
    /// can override).
    /// </summary>
    public static TimeSpan MaxRunAge(TimeSpan approvalLifetime) => approvalLifetime + 2 * JobLimits.Lease;

    /// <summary>Why a run did not call the model: the job spent the day's tokens (<paramref name="cap"/>, the configured budget).</summary>
    public static string OverBudget(Job job, long cap)
    {
        var budget = $"It's over today's budget of {cap.ToString("N0", CultureInfo.InvariantCulture)} tokens";
        return IsSpent(job) ? $"{budget}, so it didn't run. {OnceIsDone}" : $"{budget}, so this run was skipped.";
    }

    /// <summary>Why a run did not call a paid model (or stopped mid-run): a hard spend cap is active.</summary>
    public static string OverSpendCap(Job job, string reason) =>
        IsSpent(job) ? $"{reason} {OnceIsDone}" : $"{reason} This run was skipped.";

    internal static bool IsOnce(Job job) => job.Schedule.Once is not null;

    /// <summary>A one-shot with no next run (its time was claimed): it is never run again. One still ahead (a run now) is not spent.</summary>
    internal static bool IsSpent(Job job) => IsOnce(job) && job.NextRunAt is null;

    /// <summary>A one-shot whose time has been claimed, still on: with nothing more to run, its run's end makes it done (or, failed, retried).</summary>
    internal static bool HasNoTimeLeft(Job job) => IsOnce(job) && job.NextRunAt is null && job.State == JobState.On;

    // Why the run paused the job instead of running it (scheduling design §3, lifecycle). Shown on the Jobs page.
    public const string OwnerLeft = "Paused because the person it runs for is no longer in this organization. It won't run unless it is resumed.";
    public const string OwnerDeactivated = "Paused because the person it runs for was deactivated. It won't run unless they are reactivated and it is resumed.";
    public const string AgentLeft = "Paused because its agent is no longer in the private chat. It won't run unless it is resumed.";
    public const string RoomLeft = "Paused because its private chat with the agent is gone. It won't run unless it is resumed.";
    public const string OwnerLeftRoom = "Paused because the person it runs for is no longer in its private chat with the agent. It won't run unless it is resumed.";
    public const string RoomArchived = "Paused because its private chat is archived. Restore the chat, then resume the job.";
    public const string SharedAgentLeft = "Paused because its agent is no longer in the shared room. It won't run unless it is resumed.";
    public const string SharedRoomLeft = "Paused because its shared room is gone. It won't run unless it is resumed.";
    public const string SharedOwnerLeftRoom = "Paused because the person it runs for is no longer in the shared room. It won't run unless it is resumed.";
    public const string SharedRoomArchived = "Paused because its shared room is archived. Restore the room, then resume the job.";

    /// <summary>
    /// The claim (scheduling design §4 step 1), against the job as loaded and the turn its run started, if any:
    /// <list type="bullet">
    /// <item>Due, with no run: the run is set (<see cref="JobIds.RunId"/> from the due time and attempt), the next run moves to the
    /// first time strictly after <paramref name="now"/> (so a job missed while the app was down runs once), and the run is sent.</item>
    /// <item>A run whose lease has lapsed, with a turn that is running, waiting for a card, or still to start (<see cref="StillToStart"/>):
    /// the lease moves on, and nothing is sent, so there is no second turn and no second card.</item>
    /// <item>A lapsed run whose turn has ended: closed with that turn's outcome, as its <see cref="JobRunEnded"/> would have.</item>
    /// <item>A lapsed run whose turn never started (its <see cref="RunJob"/> was lost, or its turn's start was skipped or
    /// dead-lettered, which leaves the turn queued with nothing to start it): closed as failed.</item>
    /// <item>Anything else (not on, not due, a lease still running): nothing.</item>
    /// </list>
    /// </summary>
    /// <paramref name="chat"/> is the turn's chat, read only for a turn that is still queued. A lapsed run older than
    /// <paramref name="maxRunAge"/> (<see cref="MaxRunAge"/>) is closed as failed whatever its turn is doing. Its age is measured from
    /// when the run was first claimed (<see cref="JobRun.ClaimedFirstAt"/>, which no lease renewal moves), or from its due time for a
    /// run stored before that was kept.
    /// <para>A run that ends here without having done its work is closed against <paramref name="scene"/>, the job's world as the claim
    /// read it (<see cref="JobFailures.Failed"/>: a one-shot's ladder, the owner's outage, the job's own faults), and may post a notice in
    /// the Briefs chat; one that did its work may close the owner's outage. A one-shot's retry is claimed like any due run, as a new run
    /// (its attempt is part of its run id) that keeps the one-shot's own due time, with a first claim of its own.</para>
    public static (IStorageAction<Job>, IEnumerable<IMartenOp>, OutgoingMessages) Claim(Job job, TurnRecord? turn, ConversationThread? chat,
        JobScene? scene, TimeSpan maxRunAge, DateTimeOffset now)
    {
        if (job.State != JobState.On) return (Storage.Nothing<Job>(), [], []);

        if (job.Run is null)
        {
            if (job.NextRunAt is not { } nextAt || nextAt > now) return (Storage.Nothing<Job>(), [], []);
            // The due run, by the one rule "run now" uses too (JobChanges.TakeDue): a ladder retry keeps its one-shot's own due time.
            var run = JobChanges.TakeDue(job, now);
            return (Storage.Update(job), [], [new RunJob(job.Id, run.RunId)]);
        }

        if (job.Run.ClaimedAt > now - JobLimits.Lease) return (Storage.Nothing<Job>(), [], []);

        if (Renews(job, turn, chat, maxRunAge, now))
        {
            job.Run = job.Run with { ClaimedAt = now };
            return (Storage.Update(job), [], []);
        }
        var world = scene ?? throw new InvalidOperationException("A claim that may close a run reads the job's scene first (ClaimJobHandler).");

        if (job.Run.TurnId is null || turn is { Status: TurnStatus.Queued } && !StillToStart(turn, chat))
        {
            var (lost, posts) = JobFailures.Failed(job, JobFailures.NotStarted, ranAt: now, world, now);
            return (Storage.Update(job), lost, posts);
        }

        // A turn still under way here is past the bound (Renews holds the one clock: the run's age from its first claim), so it is let go
        // whatever it is doing. A turn that ended is closed below with its own outcome, however old its run.
        if (turn is { Status: TurnStatus.Queued or TurnStatus.Started or TurnStatus.AwaitingApproval })
        {
            var lead = turn is { Status: TurnStatus.Queued } ? JobFailures.NotStarted : JobFailures.NotFinished;
            var (held, posts) = JobFailures.Failed(job, lead, ranAt: turn?.StartedAt ?? now, world, now);
            return (Storage.Update(job), held, posts);
        }

        // Ended (or gone with its chat): closed with what it did. A turn that ended without a JobRunEnded reaching the job (a lost
        // message, or one that failed before it started) is closed here, so a run never sticks.
        var (ended, told) = End(job, EndingOf(turn), turn, messageId: null, world, now);
        return (Storage.Update(job), ended, told);
    }

    /// <summary>
    /// Whether a claim of a run under way only renews its lease: its lease has lapsed, its turn is still to start, running, or waiting for
    /// a card, and it is younger than <paramref name="maxRunAge"/>. Every other lapsed run is closed (and may post a notice). One function,
    /// so the claim's Load (which reads the job's scene and locks its chat only for a close) and its decision never disagree.
    /// </summary>
    public static bool Renews(Job job, TurnRecord? turn, ConversationThread? chat, TimeSpan maxRunAge, DateTimeOffset now) =>
        job is { State: JobState.On, Run: { TurnId: not null } run } && run.ClaimedAt <= now - JobLimits.Lease
        && turn is { Status: TurnStatus.Queued or TurnStatus.Started or TurnStatus.AwaitingApproval }
        && (turn.Status != TurnStatus.Queued || StillToStart(turn, chat))
        && now - (run.ClaimedFirstAt ?? run.DueAt) <= maxRunAge;

    /// <summary>
    /// Whether a queued turn will still start: its chat is open, and either a turn holds the chat (this turn's start waits behind it,
    /// or will join the waiting line) or this turn is in the waiting line, where the turn ahead hands it the chat or its own backstop
    /// retry starts it. A queued turn with neither was skipped before it started (its room archived, its agent or owner gone) or its
    /// start was dead-lettered, and nothing will ever start it.
    /// </summary>
    private static bool StillToStart(TurnRecord turn, ConversationThread? chat) =>
        chat is { Closed: false } && (chat.ActiveTurn is not null || chat.Waiting.Any(q => q.TurnId == turn.Id));

    /// <summary>How a turn that is no longer running ended, read from its record: posted, silent (passed, unless a person stopped it: <see cref="JobEndings.ForPass"/>) or failed.</summary>
    private static string EndingOf(TurnRecord? turn) => turn?.Status switch
    {
        TurnStatus.Completed => JobEndings.Completed,
        TurnStatus.Passed => JobEndings.ForPass(turn?.PassReason),
        _ => JobEndings.Failed,
    };

    /// <summary>
    /// The start of a claimed run (scheduling design §4 step 2), under the Briefs chat's lock (<paramref name="chat"/>, null or closed
    /// when there is none open):
    /// <list type="bullet">
    /// <item>The job is paused, with the reason, when its owner has left the org (a stored role this build does not know counts as
    /// not in it), its agent has left, or its owner's private room with the agent is gone, left or archived. Nothing is posted.</item>
    /// <item>Over the day's cap, in the job's zone: the run ends as over budget, with no turn and no model.</item>
    /// <item>Otherwise the trigger is posted in the owner's private room only (<see cref="Room.PrivateRoomId"/>): the job's
    /// instruction, as acting for its owner, with its turn queued, both in the open Briefs chat or in a new one. The run keeps the
    /// turn's id, and the turn is sent.</item>
    /// </list>
    /// <paramref name="room"/> must be the owner's private room with the job's agent: the handler loads no other. While
    /// <paramref name="jobsPaused"/> (the org's switch went on after the claim), the run gives the job back instead and reads nothing else.
    /// <para>A job with a check (Task 8b) first sends its check (<see cref="RunCheck"/>, on its own queue) and posts nothing; the check's
    /// answer (<see cref="CheckDone"/>) sends this run again once it has kept what the check found (<see cref="JobRun.SeenDigest"/>), and
    /// only then is the trigger posted, marked gated, so its turn's first step reads the check's output. Every rule above applies to both
    /// arrivals: the one rule for a run's start.</para>
    /// </summary>
    public static (IEnumerable<IMartenOp>, OutgoingMessages) Start(Job job, bool jobsPaused, Person? owner, AgentDefinition? agent, Room? room,
        IEventStream<ConversationThread>? chat, long dailyTokens, DateTimeOffset now, SpendCapVerdict? spendCap = null)
    {
        var run = job.Run!;
        if (Halted(job, jobsPaused, owner, agent, room) is { } halted) return halted;

        if (job.TokensDay == Today(job, now) && job.TokensToday >= dailyTokens)
        {
            var before = job.Last;
            var willPost = !(before is { Outcome: JobOutcomes.OverBudget } last && Today(job, last.RanAt) == Today(job, now));
            var overBudgetThreadId = chat is { Aggregate: { Closed: false } } c ? c.Id
                : willPost ? JobIds.BriefsThreadId(JobIds.NoticeId(run.RunId, "over-budget"))
                : room?.BriefsThreadId;
            Close(job, JobOutcomes.OverBudget, ranAt: now, messageId: null, error: OverBudget(job, dailyTokens), now,
                roomId: room?.Id, threadId: overBudgetThreadId, turnId: null, tokensUsed: 0, endedAt: now);
            // One notice a day, in the open Briefs chat or a new one (Task 6): the room was checked just above.
            return JobFailures.OverBudget(job, before, run.RunId, dailyTokens, owner, agent, room, chat, [MartenOps.Update(job)], now);
        }

        var place = room!;
        var trigger = JobIds.TriggerId(run.RunId);
        var turn = TurnIds.ForTrigger(trigger, job.Agent).Value;
        // A check not yet run: run it first, and post nothing. Its answer names the turn a woken run will start (the output is kept under
        // it) unless the job has no instruction, whose output is posted as it is.
        if (job.Check is { } check && run.SeenDigest is null)
            return ([], [new RunCheck(job.Id, run.RunId, job.OrgId, JobChecks.OutputScope(job).ToString(), job.Instruction is null ? null : turn, job.Digest, [.. check.Fetch],
                check.Script)]);
        if (job.Arrival is { } arrival && run.SeenDigest is null)
        {
            if (arrival.Source == JobArrivalSource.Webhook)
            {
                Close(job, JobOutcomes.NothingNew, ranAt: now, messageId: null, error: null, now,
                    roomId: place.Id, threadId: chat?.Id, turnId: null, tokensUsed: 0, endedAt: now);
                return ([MartenOps.Update(job)], []);
            }
            return ([], [new RunArrivalCheck(
                job.Id, run.RunId, job.OrgId, job.Owner, JobChecks.OutputScope(job).ToString(),
                job.Instruction is null ? null : turn, job.Digest,
                (int)arrival.Source, (int)arrival.Mode, arrival.AccountId, arrival.Folder,
                arrival.FromFilter, arrival.SubjectFilter, arrival.UnreadOnly, arrival.LookaheadHours,
                arrival.LastCheckedAt, arrival.LastCursor, arrival.SeenKeys is null ? null : [.. arrival.SeenKeys],
                Agent: job.Agent, SharedRoom: job.TargetRoomId is not null)]);
        }
        if (job.Instruction is not null && spendCap is { Blocked: true })
        {
            var before = job.Last;
            var err = OverSpendCap(job, spendCap.UserMessage!);
            var willPost = !(before is { Outcome: JobOutcomes.OverBudget } last
                && last.RanAt.UtcDateTime.Date == now.UtcDateTime.Date
                && string.Equals(last.Error, err, StringComparison.Ordinal));
            var capThreadId = chat is { Aggregate: { Closed: false } } capChat ? capChat.Id
                : willPost ? JobIds.BriefsThreadId(JobIds.NoticeId(run.RunId, "spend-cap"))
                : room?.BriefsThreadId;
            Close(job, JobOutcomes.OverBudget, ranAt: now, messageId: null, error: err, now,
                roomId: room?.Id, threadId: capThreadId, turnId: null, tokensUsed: 0, endedAt: now);
            return JobFailures.OverSpendCap(job, before, run.RunId, spendCap.UserMessage!, owner, agent, room, chat, [MartenOps.Update(job)], now);
        }
        var open = chat is { Aggregate: { Closed: false } } ? chat : null;
        var threadId = open?.Id ?? JobIds.BriefsThreadId(run.RunId);
        // Only a job whose check has run gets here with a check (one not yet run returned above): its trigger is gated, and its turn's
        // first step reads the check's output.
        var gated = run.SeenDigest is not null;
        object[] posted =
        [
            new MessagePosted(trigger, threadId, place.Id, place.OrgId, AuthorKind.Job, job.Id.ToString(), job.Instruction ?? "",
                Scope.Room(new RoomId(place.Id)).ToString(), now, null,
                Job: new JobPost(JobPart.Trigger, job.Owner, job.Name, Gated: gated, SharedRoom: job.TargetRoomId is not null),
                OffRecord: open?.Aggregate?.OffRecord == true),
            new TurnQueued(turn, job.Agent, trigger, TurnMode.Required),
        ];

        job.Run = run with { TurnId = turn, ThreadId = threadId };
        List<IMartenOp> ops = [MartenOps.Update(job)];
        if (open is not null)
        {
            open.AppendMany(posted);
        }
        else
        {
            // No open chat (none yet, or the one there was is deleted): a new one, named for the run so a retry makes the same one. Two
            // runs that both find none both write the room; its version check lets one win, and the other is retried and finds it.
            ops.Add(MartenOps.StartStream<ConversationThread>(threadId,
                [new ThreadStarted(threadId, place.Id, place.OrgId, BriefsTitle, job.Owner), .. posted]));
            place.BriefsThreadId = threadId;
            ops.Add(MartenOps.Update(place));
        }

        return (ops, [new RunTurn(threadId, trigger, job.Agent, TurnMode.Required), new BroadcastMessage(trigger, threadId)]);
    }

    /// <summary>
    /// Why a run that is to start (or to go on, after its check) stops with nothing run, or null to go on: while the org's jobs are
    /// paused (<paramref name="jobsPaused"/>) the run gives the job back; when its owner, agent or private chat is not as the job needs
    /// it (<see cref="WhyPause"/>), the job is paused with the reason. Either way the run lets go and the last run stays what it was.
    /// </summary>
    internal static (IEnumerable<IMartenOp>, OutgoingMessages)? Halted(Job job, bool jobsPaused, Person? owner, AgentDefinition? agent, Room? room)
    {
        var run = job.Run!;
        if (jobsPaused)
        {
            // Jobs were paused for everyone after this run was claimed. The run gives the job back: it lets go, and the job is due at the
            // time this run was due, so once the switch is off the missed run runs once, late (as after downtime; the claim then moves the
            // next run on as it always does). Nothing runs and the last run is unchanged meanwhile. Decided (default behavior).
            job.Run = null;
            job.NextRunAt = job.Arrival?.Source == JobArrivalSource.Webhook
                ? null
                : job.NextRunAt is { } next && next < run.DueAt ? next : run.DueAt;
            return ([MartenOps.Update(job)], []);
        }
        if (WhyPause(job, owner, agent, room) is { } why)
        {
            // A one-shot whose time has passed (a retry on its ladder) cannot be resumed (JobChanges.Resume), so its reason does not say to.
            JobChanges.Pause(job, by: null, IsSpent(job) ? $"{why[..(why.IndexOf(". ", StringComparison.Ordinal) + 1)]} {OnceIsDone}" : why);
            // The run ends here, having run nothing: it lets go of the job, and the last run stays what it was.
            job.Run = null;
            return ([MartenOps.Update(job)], []);
        }
        return null;
    }

    internal static string? WhyPause(Job job, Person? owner, AgentDefinition? agent, Room? room)
    {
        if (owner is null || owner.OrgId != job.OrgId || !Enum.IsDefined(owner.Role)) return OwnerLeft;
        if (owner.DisabledAt is not null) return OwnerDeactivated;
        var shared = job.TargetRoomId is not null;
        if (!AgentRules.CanRun(agent, job.OrgId)) return shared ? SharedAgentLeft : AgentLeft;
        if (room is null || room.Gone || room.OrgId != job.OrgId || (shared && room.Kind != RoomKind.Shared))
            return shared ? SharedRoomLeft : RoomLeft;
        if (!room.People.Contains(job.Owner)) return shared ? SharedOwnerLeftRoom : OwnerLeftRoom;
        if (!room.Agents.Contains(job.Agent)) return shared ? SharedAgentLeft : AgentLeft;
        if (room.Archived) return shared ? SharedRoomArchived : RoomArchived;
        return null;
    }

    /// <summary>
    /// The end of a run whose turn ended (<paramref name="ending"/>, one of <see cref="JobEndings"/>): its outcome becomes the last run,
    /// the run lets go of the job, and the turn's tokens (its compactions' included, <see cref="TurnRecord"/>) count toward the day. A
    /// failed turn is closed against <paramref name="scene"/> (<see cref="JobFailures.Failed"/>); a turn that did its work closes its
    /// owner's outage (<see cref="JobFailures.Worked"/>). Returns what else to store and send: the notices and the outage.
    /// <para>The digest (Task 8b, spec §4 step 4): only a run that ended <see cref="JobEndings.Completed"/> or <see cref="JobEndings.Silent"/>
    /// accepts what its check saw (<see cref="JobRun.SeenDigest"/> becomes <see cref="Job.Digest"/>); any other end keeps the old digest, so
    /// the next run sees the same change again. <paramref name="output"/> is a job with no instruction's check output, posted first, in the
    /// same chat and commit as any notice (CheckDone).</para>
    /// </summary>
    public static (List<IMartenOp>, OutgoingMessages) End(Job job, string ending, TurnRecord? turn, Guid? messageId, JobScene scene,
        DateTimeOffset now, (Guid Id, string Text)? output = null)
    {
        var run = job.Run!;
        var runId = run.RunId;
        var today = Today(job, now);
        if (job.TokensDay != today)
        {
            job.TokensDay = today;
            job.TokensToday = 0;
        }
        var tokensUsed = (turn?.InputTokens ?? 0) + (turn?.OutputTokens ?? 0);
        job.TokensToday += tokensUsed;
        var ranAt = turn?.StartedAt ?? now;
        if (ending is not (JobEndings.Completed or JobEndings.Silent))
        {
            if (turn is { Status: TurnStatus.Failed } && SpendCapMessages.IsSpendCapReason(turn.FailureReason))
            {
                var before = job.Last;
                var stripped = SpendCapMessages.StripPrefix(turn.FailureReason!);
                var err = OverSpendCap(job, stripped);
                var willPost = !(before is { Outcome: JobOutcomes.OverBudget } last
                    && last.RanAt.UtcDateTime.Date == now.UtcDateTime.Date
                    && string.Equals(last.Error, err, StringComparison.Ordinal));
                var capRoomId = scene.Room?.Id ?? (AgentId.TryParse(job.Agent, out var capAgentId) ? job.EffectiveRoomId(capAgentId) : (Guid?)null);
                var capOpenBriefsId = scene.Briefs is { Aggregate: { Closed: false } } cb ? cb.Id : (Guid?)null;
                var capThreadId = turn.ThreadId != Guid.Empty ? turn.ThreadId
                    : run.ThreadId
                    ?? capOpenBriefsId
                    ?? (willPost ? JobIds.BriefsThreadId(JobIds.NoticeId(runId, "spend-cap")) : scene.Room?.BriefsThreadId);
                Close(job, JobOutcomes.OverBudget, ranAt, messageId: null, error: err, now,
                    roomId: capRoomId, threadId: capThreadId, turnId: turn.Id, tokensUsed: tokensUsed, endedAt: now);
                return JobFailures.OverSpendCap(job, before, runId, stripped, scene.Owner, scene.Agent, scene.Room, scene.Briefs, [], now);
            }
            return JobFailures.Failed(job, JobFailures.NotFinished, ranAt, scene, now, tokensUsed: tokensUsed);
        }

        // A one-shot on its ladder whose run did its work (a run now, which is the only way to jump a rung) is finished: the waiting rung
        // is cancelled, so it is not posted twice.
        if (IsOnce(job) && job.Attempt > 0) job.NextRunAt = null;
        if (run.SeenDigest is { } seen && seen != job.Digest)
        {
            job.Digest = seen;
            job.DigestAt = now;
        }
        var roomId = scene.Room?.Id ?? (AgentId.TryParse(job.Agent, out var agentId) ? job.EffectiveRoomId(agentId) : (Guid?)null);
        var openBriefsId = scene.Briefs is { Aggregate: { Closed: false } } b ? b.Id : (Guid?)null;
        var threadId = turn?.ThreadId ?? run.ThreadId ?? openBriefsId ?? (output is { } o ? JobIds.BriefsThreadId(o.Id) : scene.Room?.BriefsThreadId);
        Close(job, ending == JobEndings.Completed ? JobOutcomes.Posted : JobOutcomes.NothingNew, ranAt, messageId, error: null, now,
            roomId: roomId, threadId: threadId, turnId: turn?.Id ?? run.TurnId, tokensUsed: tokensUsed, endedAt: now);
        return JobFailures.Worked(job, runId, scene, now, output);
    }

    /// <summary>The lead of a run's last result when its check failed (Task 8b); what failed follows it.</summary>
    internal const string CheckFailed = "The check failed.";

    /// <summary>
    /// A run's check is done (Task 8b, scheduling design §4 step 2 and §5), under the Briefs chat's lock (<paramref name="scene"/>):
    /// <list type="bullet">
    /// <item>A job no longer on (paused while its check ran), or one whose org is gone: the run lets go, nothing is posted, and the last
    /// run and the digest stay as they were. The org's switch, or an owner, agent or chat that is gone, stops the run as its start would
    /// (<see cref="Halted"/>).</item>
    /// <item>A fault: closed as failed (<see cref="JobFailures.Failed"/>), with what the check said. The job's own fault is counted (five in
    /// a row pause it); a site that was down is that site's outage, never the job's fault; a check that could not run is the owner's outage.
    /// The digest stays.</item>
    /// <item>Nothing new (<see cref="JobChecks.NothingNew"/>): closed as nothing new, as a silent turn's end closes a run, with no model and
    /// no tokens.</item>
    /// <item>A job with no instruction: its output is posted as it is (an output post), and the run ends as posted, with the digest
    /// accepted in the same commit (no turn will end it).</item>
    /// <item>Otherwise the run keeps what its check saw (<see cref="JobRun.SeenDigest"/>), and is sent again (<see cref="RunJob"/>): its
    /// start posts the trigger, gated, so its turn reads the output first. The digest is accepted only when that turn ends well.</item>
    /// </list>
    /// A check that fetched every page closes each site outage this job failed in.
    /// </summary>
    public static (IEnumerable<IMartenOp>, OutgoingMessages) Checked(Job job, CheckDone done, JobScene scene, DateTimeOffset now)
    {
        var run = job.Run!;
        if (job.State != JobState.On || scene.Org is null)
        {
            job.Run = null;
            return ([MartenOps.Update(job)], []);
        }
        if (Halted(job, scene.Org.JobsPaused, scene.Owner, scene.Agent, scene.Room) is { } halted) return halted;

        if (done.Fault is not null || done.Output is not { } output)
        {
            var problem = done.Error ?? "It gave no answer.";
            var check = done.Fault switch
            {
                CheckFaults.Own => new CheckFailure(JobFault.Own, problem),
                CheckFaults.SourceDown when done.Source is { } site => new CheckFailure(JobFault.Outage, problem, site),
                _ => new CheckFailure(JobFault.Outage, problem),
            };
            var (failed, told) = JobFailures.Failed(job, CheckFailed, ranAt: now, scene, now, check);
            return ([MartenOps.Update(job), .. failed], told);
        }

        var digest = JobChecks.Digest(output);
        // A job with no instruction posts what its check prints, so a check that printed nothing has nothing to post: nothing new.
        if (JobChecks.NothingNew(output, digest, job.Digest) || job.Instruction is null && string.IsNullOrWhiteSpace(output))
        {
            var (ended, told) = End(job, JobEndings.Silent, turn: null, messageId: null, scene, now);
            return ([MartenOps.Update(job), .. ended], told);
        }
        job.Run = run with { SeenDigest = digest };
        if (job.Instruction is null)
        {
            var post = JobIds.OutputId(run.RunId);
            // The line naming a redirect's host, if any, leads the post as it leads what a woken turn reads; the digest is the output's alone.
            var (ended, told) = End(job, JobEndings.Completed, turn: null, messageId: post, scene, now,
                output: (post, done.Note is { } note ? $"{note}\n{output}" : output));
            return ([MartenOps.Update(job), .. ended], told);
        }

        var (answered, notices) = JobFailures.SitesAnswered(job, run.RunId, scene, now);
        notices.Add(new RunJob(job.Id, run.RunId));
        return ([MartenOps.Update(job), .. answered], notices);
    }

    /// <summary>
    /// Handles completion of a mail/calendar arrival trigger check: updates the job's arrival cursor and seen keys, then
    /// wakes or silently closes the run using the same gate rules as <see cref="Checked"/> (honoring <see cref="ArrivalCheckDone.ForceWake"/>
    /// for scheduled morning briefs).
    /// </summary>
    public static (IEnumerable<IMartenOp>, OutgoingMessages) ArrivalChecked(Job job, ArrivalCheckDone done, JobScene scene, DateTimeOffset now)
    {
        if (job.Arrival is not null && done.Fault is null)
        {
            job.Arrival = job.Arrival with
            {
                LastCheckedAt = done.CheckedAt ?? job.Arrival.LastCheckedAt,
                LastCursor = done.UpdatedCursor ?? job.Arrival.LastCursor,
                SeenKeys = done.UpdatedSeenKeys ?? job.Arrival.SeenKeys,
            };
        }

        if (done.ForceWake && done.Fault is null && done.Output is { } outText && !JobTools.IsSilent(outText))
        {
            if (job.State != JobState.On || scene.Org is null)
            {
                job.Run = null;
                return ([MartenOps.Update(job)], []);
            }
            if (Halted(job, scene.Org.JobsPaused, scene.Owner, scene.Agent, scene.Room) is { } halted) return halted;

            var run = job.Run!;
            job.Run = run with { SeenDigest = JobChecks.Digest(outText) };
            if (job.Instruction is null)
            {
                var post = JobIds.OutputId(run.RunId);
                var (ended, told) = End(job, JobEndings.Completed, turn: null, messageId: post, scene, now, output: (post, outText));
                return ([MartenOps.Update(job), .. ended], told);
            }
            var (answered, notices) = JobFailures.SitesAnswered(job, run.RunId, scene, now);
            notices.Add(new RunJob(job.Id, run.RunId));
            return ([MartenOps.Update(job), .. answered], notices);
        }

        return Checked(job, new CheckDone(done.JobId, done.RunId, done.Output, done.Fault, done.Error, done.Source), scene, now);
    }

    /// <summary>
    /// Ends the run: the last run is <paramref name="outcome"/>, due when the run was due and run at <paramref name="ranAt"/>; the run
    /// lets go of the job; a one-shot with no time left is done. Also prepends a bounded <see cref="JobRunRecord"/> to
    /// <see cref="Job.RecentRuns"/>.
    /// </summary>
    internal static void Close(Job job, string outcome, DateTimeOffset ranAt, Guid? messageId, string? error, DateTimeOffset now,
        Guid? roomId = null, Guid? threadId = null, Guid? turnId = null, long tokensUsed = 0, DateTimeOffset? endedAt = null)
    {
        var run = job.Run;
        var runId = run?.RunId ?? Guid.NewGuid();
        var dueAt = run?.DueAt ?? now;
        var finishedAt = endedAt ?? now;
        var resolvedTurnId = turnId ?? run?.TurnId;
        var resolvedThreadId = threadId ?? run?.ThreadId;

        job.Last = new JobLast(dueAt, ranAt, outcome, messageId, error, roomId, resolvedThreadId, resolvedTurnId, tokensUsed, finishedAt);
        job.RecentRuns ??= [];
        job.RecentRuns.Insert(0, new JobRunRecord(
            runId, dueAt, ranAt, finishedAt, outcome, roomId, resolvedThreadId, resolvedTurnId, messageId, tokensUsed, error));
        if (job.RecentRuns.Count > JobLimits.MaxRecentRuns)
            job.RecentRuns.RemoveRange(JobLimits.MaxRecentRuns, job.RecentRuns.Count - JobLimits.MaxRecentRuns);

        job.Run = null;
        if (job.Schedule.Once is not null && job.NextRunAt is null && job.State == JobState.On)
        {
            job.State = JobState.Done;
            job.DoneAt = now;
        }
    }

    /// <summary>The day it is in the job's zone (UTC for a zone this host does not know), which the day's tokens count.</summary>
    public static DateOnly Today(Job job, DateTimeOffset now)
    {
        var local = TimeZoneInfo.TryFindSystemTimeZoneById(job.TimeZone, out var zone) ? TimeZoneInfo.ConvertTime(now, zone) : now.ToUniversalTime();
        return DateOnly.FromDateTime(local.DateTime);
    }
}
