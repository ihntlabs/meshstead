using System.Globalization;
using JasperFx.Events;
using Marten;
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
    /// What comes after a run that did not do its work, true for the job as it is: a one-shot is not run again, a paused job runs
    /// only once it is resumed, and any other job runs at its next time.
    /// </summary>
    private static string WhatNext(Job job) =>
        IsOnce(job) ? OnceIsDone
        : job.State == JobState.Paused ? "The job is paused. It runs again once it is resumed."
        : "The job runs again at its next time.";

    /// <summary>
    /// A run that was claimed and whose turn never started: its RunJob was lost, or its turn's start was skipped or dead-lettered.
    /// </summary>
    public static string NotStarted(Job job) => "The run didn't start. " + WhatNext(job);

    /// <summary>A run whose turn failed, or that was held past <see cref="MaxRunAge"/>.</summary>
    public static string DidNotFinish(Job job) => "The run didn't finish. " + WhatNext(job);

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
        return IsOnce(job) ? $"{budget}, so it didn't run. {OnceIsDone}" : $"{budget}, so this run was skipped.";
    }

    private static bool IsOnce(Job job) => job.Schedule.Once is not null;

    // Why the run paused the job instead of running it (scheduling design §3, lifecycle). Shown on the Jobs page.
    public const string OwnerLeft = "Paused because the person it runs for is no longer in this organization. It won't run unless it is resumed.";
    public const string OwnerIsGuest = "Paused because the person it runs for is now a guest, and guests can't have jobs. It won't run unless it is resumed.";
    public const string AgentLeft = "Paused because its agent is no longer in the private chat. It won't run unless it is resumed.";
    public const string RoomLeft = "Paused because its private chat with the agent is gone. It won't run unless it is resumed.";
    public const string OwnerLeftRoom = "Paused because the person it runs for is no longer in its private chat with the agent. It won't run unless it is resumed.";
    public const string RoomArchived = "Paused because its private chat is archived. Restore the chat, then resume the job.";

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
    public static (IStorageAction<Job>, OutgoingMessages) Claim(Job job, TurnRecord? turn, ConversationThread? chat, TimeSpan maxRunAge,
        DateTimeOffset now)
    {
        if (job.State != JobState.On) return (Storage.Nothing<Job>(), []);

        if (job.Run is null)
        {
            if (job.NextRunAt is not { } dueAt || dueAt > now) return (Storage.Nothing<Job>(), []);
            var runId = JobIds.RunId(job, dueAt, job.Attempt);
            job.Run = new JobRun(runId, dueAt, ClaimedAt: now, TurnId: null, SeenDigest: null, ClaimedFirstAt: now);
            job.NextRunAt = JobTimes.Next(job.Schedule, job.TimeZone, now);
            return (Storage.Update(job), [new RunJob(job.Id, runId)]);
        }

        if (job.Run.ClaimedAt > now - JobLimits.Lease) return (Storage.Nothing<Job>(), []);

        if (job.Run.TurnId is null || turn is { Status: TurnStatus.Queued } && !StillToStart(turn, chat))
        {
            Close(job, JobOutcomes.Failed, ranAt: now, messageId: null, error: NotStarted(job), now);
            return (Storage.Update(job), []);
        }

        // The bound: whatever the turn is doing (still to start, running, waiting for a card), a run this old is let go. Its age counts
        // from when it was first claimed, never from when it was due (a job claimed late, after downtime or a give-back, keeps its old due
        // time) and never from its lease (which every claim renews). A run stored before the first claim was kept counts from its due time.
        if (now - (job.Run.ClaimedFirstAt ?? job.Run.DueAt) > maxRunAge)
        {
            var error = turn is { Status: TurnStatus.Queued } ? NotStarted(job) : DidNotFinish(job);
            Close(job, JobOutcomes.Failed, ranAt: turn?.StartedAt ?? now, messageId: null, error, now);
            return (Storage.Update(job), []);
        }

        if (turn is { Status: TurnStatus.Queued or TurnStatus.Started or TurnStatus.AwaitingApproval })
        {
            job.Run = job.Run with { ClaimedAt = now };
            return (Storage.Update(job), []);
        }

        // Ended (or gone with its chat): closed with what it did. A turn that ended without a JobRunEnded reaching the job (a lost
        // message, or one that failed before it started) is closed here, so a run never sticks.
        End(job, EndingOf(turn), turn, messageId: null, now);
        return (Storage.Update(job), []);
    }

    /// <summary>
    /// Whether a queued turn will still start: its chat is open, and either a turn holds the chat (this turn's start waits behind it,
    /// or will join the waiting line) or this turn is in the waiting line, where the turn ahead hands it the chat or its own backstop
    /// retry starts it. A queued turn with neither was skipped before it started (its room archived, its agent or owner gone) or its
    /// start was dead-lettered, and nothing will ever start it.
    /// </summary>
    private static bool StillToStart(TurnRecord turn, ConversationThread? chat) =>
        chat is { Closed: false } && (chat.ActiveTurn is not null || chat.Waiting.Any(q => q.TurnId == turn.Id));

    /// <summary>How a turn that is no longer running ended, read from its record: posted, silent (passed) or failed.</summary>
    private static string EndingOf(TurnRecord? turn) => turn?.Status switch
    {
        TurnStatus.Completed => JobEndings.Completed,
        TurnStatus.Passed => JobEndings.Silent,
        _ => JobEndings.Failed,
    };

    /// <summary>
    /// The start of a claimed run (scheduling design §4 step 2), under the Briefs chat's lock (<paramref name="chat"/>, null or closed
    /// when there is none open):
    /// <list type="bullet">
    /// <item>The job is paused, with the reason, when its owner has left the org (or is a guest now), its agent has left, or its
    /// owner's private room with the agent is gone, left or archived. Nothing is posted.</item>
    /// <item>Over the day's cap, in the job's zone: the run ends as over budget, with no turn and no model.</item>
    /// <item>Otherwise the trigger is posted in the owner's private room only (<see cref="Room.PrivateRoomId"/>): the job's
    /// instruction, as acting for its owner, with its turn queued, both in the open Briefs chat or in a new one. The run keeps the
    /// turn's id, and the turn is sent.</item>
    /// </list>
    /// <paramref name="room"/> must be the owner's private room with the job's agent: the handler loads no other. While
    /// <paramref name="jobsPaused"/> (the org's switch went on after the claim), the run gives the job back instead and reads nothing else.
    /// </summary>
    public static (IEnumerable<IMartenOp>, OutgoingMessages) Start(Job job, bool jobsPaused, Person? owner, AgentDefinition? agent, Room? room,
        IEventStream<ConversationThread>? chat, long dailyTokens, DateTimeOffset now)
    {
        var run = job.Run!;
        if (jobsPaused)
        {
            // Jobs were paused for everyone after this run was claimed. The run gives the job back: it lets go, and the job is due at the
            // time this run was due, so once the switch is off the missed run runs once, late (as after downtime; the claim then moves the
            // next run on as it always does). Nothing runs and the last run is unchanged meanwhile. Decided (default; Jeff can override).
            job.Run = null;
            job.NextRunAt = job.NextRunAt is { } next && next < run.DueAt ? next : run.DueAt;
            return ([MartenOps.Update(job)], []);
        }
        if (WhyPause(job, owner, agent, room) is { } why)
        {
            JobChanges.Pause(job, by: null, why);
            // The run ends here, having run nothing: it lets go of the job, and the last run stays what it was.
            job.Run = null;
            return ([MartenOps.Update(job)], []);
        }

        if (job.TokensDay == Today(job, now) && job.TokensToday >= dailyTokens)
        {
            Close(job, JobOutcomes.OverBudget, ranAt: now, messageId: null, error: OverBudget(job, dailyTokens), now);
            return ([MartenOps.Update(job)], []);
        }

        var place = room!;
        var trigger = JobIds.TriggerId(run.RunId);
        var turn = TurnIds.ForTrigger(trigger, job.Agent).Value;
        var open = chat is { Aggregate: { Closed: false } } ? chat : null;
        var threadId = open?.Id ?? JobIds.BriefsThreadId(run.RunId);
        object[] posted =
        [
            new MessagePosted(trigger, threadId, place.Id, place.OrgId, AuthorKind.Job, job.Id.ToString(), job.Instruction ?? "",
                Scope.Room(new RoomId(place.Id)).ToString(), [], [], false, now, null, Job: new JobPost(JobPart.Trigger, job.Owner, job.Name)),
            new TurnQueued(turn, job.Agent, trigger, TurnMode.Required),
        ];

        job.Run = run with { TurnId = turn };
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

    private static string? WhyPause(Job job, Person? owner, AgentDefinition? agent, Room? room)
    {
        if (owner is null || owner.OrgId != job.OrgId) return OwnerLeft;
        if (owner.Role == OrgRole.Guest) return OwnerIsGuest;
        if (agent is null || agent.OrgId != job.OrgId) return AgentLeft;
        if (room is null || room.Gone || room.OrgId != job.OrgId) return RoomLeft;
        if (!room.People.Contains(job.Owner)) return OwnerLeftRoom;
        if (!room.Agents.Contains(job.Agent)) return AgentLeft;
        if (room.Archived) return RoomArchived;
        return null;
    }

    /// <summary>
    /// The end of a run whose turn ended (<paramref name="ending"/>, one of <see cref="JobEndings"/>): its outcome becomes the last run,
    /// the run lets go of the job, and the turn's tokens (its compactions' included, <see cref="TurnRecord"/>) count toward the day.
    /// </summary>
    public static Job End(Job job, string ending, TurnRecord? turn, Guid? messageId, DateTimeOffset now)
    {
        var (outcome, error) = ending switch
        {
            JobEndings.Completed => (JobOutcomes.Posted, (string?)null),
            JobEndings.Silent => (JobOutcomes.NothingNew, null),
            _ => (JobOutcomes.Failed, DidNotFinish(job)),
        };
        var today = Today(job, now);
        if (job.TokensDay != today)
        {
            job.TokensDay = today;
            job.TokensToday = 0;
        }
        job.TokensToday += (turn?.InputTokens ?? 0) + (turn?.OutputTokens ?? 0);
        Close(job, outcome, ranAt: turn?.StartedAt ?? now, messageId, error, now);
        return job;
    }

    /// <summary>
    /// Ends the run: the last run is <paramref name="outcome"/>, due when the run was due and run at <paramref name="ranAt"/>; the run
    /// lets go of the job; a one-shot with no time left is done.
    /// </summary>
    private static void Close(Job job, string outcome, DateTimeOffset ranAt, Guid? messageId, string? error, DateTimeOffset now)
    {
        var dueAt = job.Run?.DueAt ?? now;
        job.Last = new JobLast(dueAt, ranAt, outcome, messageId, error);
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
