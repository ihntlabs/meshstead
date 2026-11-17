using System.Globalization;
using JasperFx.Events;
using Marten;
using Meshstead.Agents;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Turns;
using Wolverine;
using Wolverine.Marten;

namespace Meshstead.Jobs;

/// <summary>
/// What a run that ends without doing its work can read, and post into: the job's org (its switch), owner, agent and the owner's private
/// room with the agent, the room's Briefs chat (locked, as every writer of a chat locks it), and the owner's outage with that agent. Read
/// by the claim (when it may close the run) and the end before they decide (<see cref="LoadAsync"/>); the run's start reads its own.
/// </summary>
public sealed record JobScene(Organization? Org, Person? Owner, AgentDefinition? Agent, Room? Room, IEventStream<ConversationThread>? Briefs,
    JobOutage? Outage)
{
    /// <summary>
    /// The job's scene. The documents are read in one round trip (skill wolverine-handlers-a-frame-architecture, "A-Frame with query
    /// specifications"); the room's Briefs chat is then locked, and the outage read under that lock. The outage is the owner's with the
    /// job's agent, whose notices go to that same chat, so every writer of one outage holds that chat's lock (or, with no chat yet, writes
    /// the room's version when its notice makes one). Only the owner's own private room is read, so a notice can go nowhere else.
    /// </summary>
    public static async Task<JobScene> LoadAsync(IDocumentSession session, Job job, CancellationToken ct)
    {
        var batch = session.CreateBatchQuery();
        var org = batch.Load<Organization>(job.OrgId);
        var owner = batch.Load<Person>(job.Owner);
        var agent = batch.Load<AgentDefinition>(job.Agent);
        var room = AgentId.TryParse(job.Agent, out var agentId) ? batch.Load<Room>(Room.PrivateRoomId(new PersonId(job.Owner), agentId)) : null;
        await batch.Execute(ct);

        var place = room is null ? null : await room;
        // Idiom deviation: the chat's stream id comes from a loaded document (the room's BriefsThreadId), so [WriteAggregate] cannot name
        // it; it is locked here, as RunJob's Load and PostMessage's Post lock theirs.
        var briefs = place?.BriefsThreadId is { } id ? await session.Events.FetchForExclusiveWriting<ConversationThread>(id, ct) : null;
        // Idiom deviation: the outage's id is derived from the job's owner and agent (JobIds.OutageId), not carried by the message, so
        // [Entity] cannot name it; it is read by hand, after the lock above.
        var outage = await session.LoadAsync<JobOutage>(JobIds.OutageId(job.Owner, job.Agent, JobOutageCauses.Model), ct);
        return new JobScene(await org, await owner, await agent, place, briefs, outage);
    }
}

/// <summary>Whose fault a failed run was, decided from the job's world when the run ends (<see cref="JobFailures.FaultOf"/>).</summary>
public enum JobFault
{
    /// <summary>Not the job's own: its turn failed, or its run was lost. One notice per outage (<see cref="JobOutage"/>).</summary>
    Outage,
    /// <summary>The job's own: its owner, agent or private chat is not as the job needs it. Counted; five in a row pause the job.</summary>
    Own,
    /// <summary>The org's jobs were paused for everyone: no one's fault, nothing is told, and no try is used up.</summary>
    Switch,
}

/// <summary>
/// Failures that show, and limits that hold (scheduling design §6), as pure functions of the job and its scene: a one-shot's ladder, the
/// owner's outage with an agent, the job's own faults, and the notices a run posts in the Briefs chat. Each changes the job it is given
/// and says what else to store and send; none reads or writes the store. Every sentence is one a person reads: plain, saying what is
/// true and what happens next.
/// </summary>
public static class JobFailures
{
    /// <summary>A one-shot's retries after it fails: 5 minutes, 30 minutes and 2 hours after each failure.</summary>
    public static readonly IReadOnlyList<TimeSpan> Ladder = [TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(30), TimeSpan.FromHours(2)];

    /// <summary>The job's own faults in a row that pause it.</summary>
    public const int PauseAfter = 5;

    /// <summary>
    /// How long an open outage counts as open for a new failure. Past it, the outage is treated as closed, and the next failure opens it
    /// again, with its notice and a new start: an outage that nothing closed (its only job ran out its ladder, was paused or deleted) must
    /// not silence the next one for good. A day plus the longest wait on the ladder: a daily job that fails at the same time each day,
    /// claimed a little later one day than the last, still joins its open outage, and a reminder's tries never reopen the outage they are in.
    /// Decided (default; Jeff can override).
    /// </summary>
    public static readonly TimeSpan OutageGoesStale = TimeSpan.FromDays(1) + TimeSpan.FromHours(2);

    internal const string NotStarted = "The run didn't start.";
    internal const string NotFinished = "The run didn't finish.";
    private const string SwitchOn = "Jobs are paused for everyone.";

    /// <summary>
    /// Whose fault a failed run was, from the job's world as it is now: the org's switch first (a turn it stopped is no one's fault); then
    /// anything the job needs that is gone (its owner, its agent, its private chat: the job's own, <see cref="JobRuns"/>' pause reasons);
    /// else an outage. <c>Problem</c> says what is wrong, for the job's own.
    /// </summary>
    public static (JobFault Fault, string? Problem) FaultOf(Job job, JobScene scene)
    {
        if (scene.Org is { JobsPaused: true }) return (JobFault.Switch, null);
        if (JobRuns.WhyPause(job, scene.Owner, scene.Agent, scene.Room) is { } why) return (JobFault.Own, ProblemOf(why));
        return (JobFault.Outage, null);
    }

    /// <summary>What is wrong, as one sentence, for each reason the run would pause the job (JobRuns' pause reasons).</summary>
    internal static string ProblemOf(string why) => why switch
    {
        JobRuns.OwnerLeft => "The person it runs for is no longer in this organization.",
        JobRuns.OwnerIsGuest => "The person it runs for is now a guest, and guests can't have jobs.",
        JobRuns.AgentLeft => "Its agent is no longer in the private chat.",
        JobRuns.OwnerLeftRoom => "The person it runs for is no longer in its private chat with the agent.",
        JobRuns.RoomArchived => "Its private chat is archived.",
        _ => "Its private chat with the agent is gone.",
    };

    /// <summary>
    /// A run that did not do its work (<paramref name="lead"/>: it didn't start, or didn't finish), closed against the job's world:
    /// <list type="bullet">
    /// <item>The job's own fault is counted, and the fifth in a row pauses the job with the reason. Any other failure is not counted.</item>
    /// <item>A one-shot with no time left goes on its ladder: tried again <see cref="Ladder"/> later as a new run (a new attempt, so a new
    /// run id, trigger and turn) that keeps its own due time. After the last rung its instruction is posted as it was set, and it is done.
    /// A try the org's switch stopped is given back: tried again as soon as jobs are back on, never the end of the ladder.</item>
    /// <item>An outage opens, or joins, the owner's <see cref="JobOutage"/> with the job's agent; its opening posts the one notice.</item>
    /// </list>
    /// The last run says what happened and what comes next, true for the job as it now is.
    /// </summary>
    public static (List<IMartenOp>, OutgoingMessages) Failed(Job job, string lead, DateTimeOffset ranAt, JobScene scene, DateTimeOffset now)
    {
        var runId = job.Run!.RunId;
        var (fault, problem) = FaultOf(job, scene);
        if (fault == JobFault.Own && ++job.FaultStreak >= PauseAfter)
            JobChanges.Pause(job, by: null, $"Paused after {PauseAfter} failures in a row: {problem} It won't run unless it is resumed.");

        List<(Guid Id, string Text)> notices = [];
        Guid? messageId = null;
        string error;
        if (JobRuns.HasNoTimeLeft(job) && fault == JobFault.Switch)
        {
            // The switch is no one's fault: the try is not used up. The attempt still moves on, because the stopped try's trigger and turn
            // exist and the next try needs its own; it is due now, and the tick claims it once jobs are back on.
            job.Attempt++;
            job.NextRunAt = now;
            error = $"{lead} {SwitchOn} It will be tried again after they are turned back on.";
        }
        else if (JobRuns.HasNoTimeLeft(job) && job.Attempt < Ladder.Count)
        {
            var wait = Ladder[job.Attempt];
            job.Attempt++;
            job.NextRunAt = now + wait;
            error = fault == JobFault.Own
                ? $"{lead} {problem} If that is still so when it is tried again in {Words(wait)}, the job is paused."
                : $"{lead} It will be tried again in {Words(wait)}.";
        }
        else if (JobRuns.HasNoTimeLeft(job) && fault != JobFault.Own)
        {
            // The ladder is spent: the reminder is posted as it was set, with no model, and the job is done. The tries counted are its
            // attempts, so a try the switch stopped (and gave back) is counted too: it was tried.
            var tries = job.Attempt + 1;
            var id = JobIds.NoticeId(runId, "as-set");
            notices.Add((id, $"{job.Name} couldn't run after {tries} tries, so here it is as you set it: {job.Instruction}"));
            messageId = id;
            error = $"It couldn't run after {tries} tries, so it was posted as it was set.";
        }
        else
        {
            var next = job.State != JobState.On || JobRuns.IsSpent(job) ? JobRuns.WhatNext(job) : fault switch
            {
                JobFault.Switch => "The job runs again at its next time after they are turned back on.",
                JobFault.Own => "If that is still so at its next time, the job is paused.",
                _ => JobRuns.WhatNext(job),
            };
            error = fault switch
            {
                JobFault.Switch => $"{lead} {SwitchOn} {next}",
                JobFault.Own => $"{lead} {problem} {next}",
                _ => $"{lead} {next}",
            };
        }
        JobRuns.Close(job, JobOutcomes.Failed, ranAt, messageId, error, now);

        List<IMartenOp> ops = [];
        if (fault == JobFault.Outage && Open(job, scene.Outage, now, ops))
            notices.Insert(0, (JobIds.NoticeId(runId, "outage"), Opened(job.Name)));
        return Post(job, scene.Owner, scene.Agent, scene.Room, scene.Briefs, notices, ops, now);
    }

    /// <summary>
    /// A run that did its work (it posted, or had nothing to say): the job's faults in a row start again, and an open outage that this
    /// job failed in closes, with the one "working again" notice. A job that never failed in it does not close it: the jobs that did may
    /// still be failing.
    /// </summary>
    public static (List<IMartenOp>, OutgoingMessages) Worked(Job job, Guid runId, JobScene scene, DateTimeOffset now)
    {
        job.FaultStreak = 0;
        List<IMartenOp> ops = [];
        List<(Guid, string)> notices = [];
        if (scene.Outage is { Since: not null } open && open.Jobs.Contains(job.Id))
        {
            open.Since = null;
            open.Jobs = [];
            ops.Add(MartenOps.Update(open));
            notices.Add((JobIds.NoticeId(runId, "working-again"), $"Scheduled jobs here are working again: {job.Name} ran."));
        }
        return Post(job, scene.Owner, scene.Agent, scene.Room, scene.Briefs, notices, ops, now);
    }

    /// <summary>
    /// A run skipped over the day's cap (<paramref name="before"/>: the job's last run before this one): one notice a day, the first time
    /// on the owner's day, with the sentence true for the job (a spent one-shot is done; any other job skipped this run).
    /// </summary>
    public static (List<IMartenOp>, OutgoingMessages) OverBudget(Job job, JobLast? before, Guid runId, long cap, Person? owner,
        AgentDefinition? agent, Room? room, IEventStream<ConversationThread>? briefs, List<IMartenOp> ops, DateTimeOffset now)
    {
        if (before is { Outcome: JobOutcomes.OverBudget } last && JobRuns.Today(job, last.RanAt) == JobRuns.Today(job, now)) return (ops, []);
        var budget = $"{job.Name} is over today's budget of {cap.ToString("N0", CultureInfo.InvariantCulture)} tokens";
        var text = JobRuns.IsSpent(job)
            ? $"{budget}, so it didn't run. A one-time job isn't run again; make a new one to run it."
            : $"{budget}, so this run was skipped.";
        return Post(job, owner, agent, room, briefs, [(JobIds.NoticeId(runId, "over-budget"), text)], ops, now);
    }

    // No promise of a later note: an outage that nothing closes (its only job finished, or was paused) goes stale without one.
    private static string Opened(string name) =>
        $"Scheduled jobs here couldn't run just now, starting with {name}. Each is tried again at its next time.";

    private static string Words(TimeSpan wait) =>
        wait.TotalHours >= 1 ? $"{wait.TotalHours:0} hours" : $"{wait.TotalMinutes:0} minutes";

    /// <summary>
    /// Opens the owner's outage with the job's agent, or adds the job to the open one. Returns whether this opened it (and so posts its
    /// notice). An outage open longer than <see cref="OutageGoesStale"/> counts as closed: it opens again, with a new start. The first
    /// outage is an insert and every later write a version-checked update; with the chat's lock (<see cref="JobScene.LoadAsync"/>) that
    /// makes one open per outage.
    /// </summary>
    private static bool Open(Job job, JobOutage? outage, DateTimeOffset now, List<IMartenOp> ops)
    {
        if (outage is null)
        {
            ops.Add(MartenOps.Insert(new JobOutage
            {
                Id = JobIds.OutageId(job.Owner, job.Agent, JobOutageCauses.Model), Owner = job.Owner, Agent = job.Agent,
                Cause = JobOutageCauses.Model, Since = now, Jobs = [job.Id],
            }));
            return true;
        }
        if (outage.Since is not { } since || now - since > OutageGoesStale)
        {
            outage.Since = now;
            outage.Jobs = [job.Id];
            ops.Add(MartenOps.Update(outage));
            return true;
        }
        if (!outage.Jobs.Contains(job.Id))
        {
            outage.Jobs.Add(job.Id);
            ops.Add(MartenOps.Update(outage));
        }
        return false;
    }

    /// <summary>
    /// Posts <paramref name="notices"/> as the job's notices in its owner's private room with its agent, in the open Briefs chat or a new
    /// one, as the run posts its trigger (<see cref="JobRuns.Start"/>). Nothing is posted when the room is not one the job may post in:
    /// its owner, its agent or the room is gone, its owner or agent has left it, or it is archived (<see cref="JobRuns.WhyPause"/>).
    /// </summary>
    internal static (List<IMartenOp>, OutgoingMessages) Post(Job job, Person? owner, AgentDefinition? agent, Room? room,
        IEventStream<ConversationThread>? briefs, IReadOnlyList<(Guid Id, string Text)> notices, List<IMartenOp> ops, DateTimeOffset now)
    {
        if (notices.Count == 0 || JobRuns.WhyPause(job, owner, agent, room) is not null) return (ops, []);

        var place = room!;
        var open = briefs is { Aggregate: { Closed: false } } ? briefs : null;
        // A new chat is named for the first notice, so a retried write makes the same one and two writers' chats never share an id.
        var threadId = open?.Id ?? JobIds.BriefsThreadId(notices[0].Id);
        object[] posted =
        [
            .. notices.Select(n => new MessagePosted(n.Id, threadId, place.Id, place.OrgId, AuthorKind.Job, job.Id.ToString(), n.Text,
                Scope.Room(new RoomId(place.Id)).ToString(), [], [], false, now, null, Job: new JobPost(JobPart.Notice, job.Owner, job.Name))),
        ];
        if (open is not null)
        {
            open.AppendMany(posted);
        }
        else
        {
            ops.Add(MartenOps.StartStream<ConversationThread>(threadId,
                [new ThreadStarted(threadId, place.Id, place.OrgId, JobRuns.BriefsTitle, job.Owner), .. posted]));
            place.BriefsThreadId = threadId;
            ops.Add(MartenOps.Update(place));
        }

        var messages = new OutgoingMessages();
        foreach (var (id, _) in notices) messages.Add(new BroadcastMessage(id, threadId));
        return (ops, messages);
    }
}
