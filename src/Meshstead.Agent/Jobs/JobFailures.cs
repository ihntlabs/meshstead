using System.Globalization;
using JasperFx;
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
/// room with the agent, the room's Briefs chat (locked, as every writer of a chat locks it), and the owner's outage. Read by the claim
/// and the end before they decide (<see cref="LoadAsync"/>); the run's start reads its own.
/// </summary>
public sealed record JobScene(Organization? Org, Person? Owner, AgentDefinition? Agent, Room? Room, IEventStream<ConversationThread>? Briefs,
    JobOutage? Outage)
{
    /// <summary>
    /// The job's scene. The documents are read in one round trip (skill wolverine-handlers-a-frame-architecture, "A-Frame with query
    /// specifications"); the room's Briefs chat is then locked, and the outage read under that lock, so the ends of two runs that post in
    /// one chat see each other's outage. Only the owner's own private room is read, so a notice can go nowhere else.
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
        var outage = await session.LoadAsync<JobOutage>(JobIds.OutageId(job.Owner, JobOutageCauses.Model), ct);
        return new JobScene(await org, await owner, await agent, place, briefs, outage);
    }
}

/// <summary>Whose fault a failed run was, decided from the job's world when the run ends (<see cref="JobFailures.FaultOf"/>).</summary>
public enum JobFault
{
    /// <summary>Not the job's own: its turn failed, or its run was lost. One notice per owner per outage (<see cref="JobOutage"/>).</summary>
    Outage,
    /// <summary>The job's own: its owner, agent or private chat is not as the job needs it. Counted; five in a row pause the job.</summary>
    Own,
    /// <summary>The org's jobs were paused for everyone: no one's fault, and nothing is told.</summary>
    Switch,
}

/// <summary>
/// Failures that show, and limits that hold (scheduling design §6), as pure functions of the job and its scene: a one-shot's ladder, the
/// owner's outage, the job's own faults, and the notices a run posts in the Briefs chat. Each changes the job it is given and says what
/// else to store and send; none reads or writes the store. Every sentence is one a person reads: plain, saying what is true and what
/// happens next.
/// </summary>
public static class JobFailures
{
    /// <summary>A one-shot's retries after it fails: 5 minutes, 30 minutes and 2 hours after each failure.</summary>
    public static readonly IReadOnlyList<TimeSpan> Ladder = [TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(30), TimeSpan.FromHours(2)];

    /// <summary>The job's own faults in a row that pause it.</summary>
    public const int PauseAfter = 5;

    internal const string NotStarted = "The run didn't start.";
    internal const string NotFinished = "The run didn't finish.";
    private const string SwitchOn = "Jobs are paused for everyone.";
    private const string AfterTheLadder = "It couldn't run after 4 tries, so it was posted as it was set.";

    /// <summary>
    /// A lost race on a commit (skill critterstack-troubleshooting-concurrency, "The family tree"): a version taken
    /// (<see cref="ConcurrencyException"/>), a row inserted first (<see cref="DocumentAlreadyExistsException"/>: two runs opening one
    /// outage), or an <see cref="AggregateException"/> of only those (Marten reports a commit's several failures together).
    /// </summary>
    public static bool LostRace(Exception e) => e switch
    {
        ConcurrencyException or DocumentAlreadyExistsException => true,
        AggregateException a => a.InnerExceptions.Count > 0 && a.InnerExceptions.All(LostRace),
        _ => false,
    };

    /// <summary>
    /// A lost race on a write beside the job's own (<see cref="LostRace"/>, except a version check on the <see cref="Job"/>): the owner's
    /// outage, the private room naming a new Briefs chat. The job is unchanged by the losing commit, so deciding again from the top finds
    /// what won and joins it. A lost race on the job itself is not one of these: its winner did the work.
    /// </summary>
    public static bool LostRaceBesideTheJob(Exception e) => e switch
    {
        ConcurrencyException c => c.DocType != typeof(Job).FullName,
        DocumentAlreadyExistsException => true,
        AggregateException a => a.InnerExceptions.Count > 0 && a.InnerExceptions.All(LostRaceBesideTheJob),
        _ => false,
    };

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

    // What is wrong, as one sentence, for each reason the run would pause the job (JobRuns' pause reasons).
    private static string ProblemOf(string why) => why switch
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
    /// run id, trigger and turn) that keeps its own due time. After the last rung its instruction is posted as it was set, and it is done.</item>
    /// <item>An outage opens, or joins, the owner's <see cref="JobOutage"/>; its opening posts the one notice.</item>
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
        if (JobRuns.HasNoTimeLeft(job) && job.Attempt < Ladder.Count)
        {
            var wait = Ladder[job.Attempt];
            job.Attempt++;
            job.NextRunAt = now + wait;
            error = fault switch
            {
                JobFault.Switch => $"{lead} {SwitchOn} It will be tried again after they are turned back on.",
                JobFault.Own => $"{lead} {problem} If that is still so when it is tried again in {Words(wait)}, the job is paused.",
                _ => $"{lead} It will be tried again in {Words(wait)}.",
            };
        }
        else if (JobRuns.HasNoTimeLeft(job) && fault != JobFault.Own)
        {
            // The ladder is spent: the reminder is posted as it was set, with no model, and the job is done.
            var id = JobIds.NoticeId(runId, "as-set");
            notices.Add((id, $"{job.Name} couldn't run after {Ladder.Count + 1} tries, so here it is as you set it: {job.Instruction}"));
            messageId = id;
            error = AfterTheLadder;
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
        return Post(job, scene, notices, ops, now);
    }

    /// <summary>
    /// A run that did its work (it posted, or had nothing to say): the job's faults in a row start again, and an open outage of its owner
    /// closes, with the one "working again" notice.
    /// </summary>
    public static (List<IMartenOp>, OutgoingMessages) Worked(Job job, Guid runId, JobScene scene, DateTimeOffset now)
    {
        job.FaultStreak = 0;
        List<IMartenOp> ops = [];
        List<(Guid, string)> notices = [];
        if (scene.Outage is { Since: not null } open)
        {
            open.Since = null;
            open.Jobs = [];
            ops.Add(MartenOps.Update(open));
            notices.Add((JobIds.NoticeId(runId, "working-again"), $"Scheduled jobs are working again: {job.Name} just ran."));
        }
        return Post(job, scene, notices, ops, now);
    }

    /// <summary>
    /// A run skipped over the day's cap (<paramref name="before"/>: the job's last run before this one): one notice a day, the first time
    /// on the owner's day, with the sentence true for the job (a one-shot is done; a repeating job skipped this run).
    /// </summary>
    public static (List<IMartenOp>, OutgoingMessages) OverBudget(Job job, JobLast? before, Guid runId, long cap, JobScene scene,
        List<IMartenOp> ops, DateTimeOffset now)
    {
        if (before is { Outcome: JobOutcomes.OverBudget } last && JobRuns.Today(job, last.RanAt) == JobRuns.Today(job, now)) return (ops, []);
        var budget = $"{job.Name} is over today's budget of {cap.ToString("N0", CultureInfo.InvariantCulture)} tokens";
        var text = JobRuns.IsSpent(job)
            ? $"{budget}, so it didn't run. A one-time job isn't run again; make a new one to run it."
            : $"{budget}, so this run was skipped.";
        return Post(job, scene, [(JobIds.NoticeId(runId, "over-budget"), text)], ops, now);
    }

    private static string Opened(string name) =>
        $"Scheduled jobs couldn't run just now, {name} among them. Each is tried again at its next time, and a note here will say when they're working again.";

    private static string Words(TimeSpan wait) =>
        wait.TotalHours >= 1 ? $"{wait.TotalHours:0} hours" : $"{wait.TotalMinutes:0} minutes";

    /// <summary>
    /// Opens the owner's outage, or adds the job to the open one. Returns whether this opened it (and so posts its notice). The first
    /// outage is an insert, which only one writer can make; every later one is a version-checked update, so of two runs that both found
    /// it closed, one opens it and the other retries and joins.
    /// </summary>
    private static bool Open(Job job, JobOutage? outage, DateTimeOffset now, List<IMartenOp> ops)
    {
        if (outage is null)
        {
            ops.Add(MartenOps.Insert(new JobOutage
            {
                Id = JobIds.OutageId(job.Owner, JobOutageCauses.Model), Owner = job.Owner, Cause = JobOutageCauses.Model, Since = now, Jobs = [job.Id],
            }));
            return true;
        }
        if (outage.Since is null)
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
    /// Posts <paramref name="notices"/> as the job's notices in its owner's private room, in the open Briefs chat or a new one, as the run
    /// posts its trigger (<see cref="JobRuns.Start"/>). Nothing is posted when the room is not one the job may post in (its owner, agent or
    /// chat is gone, or the chat is archived).
    /// </summary>
    internal static (List<IMartenOp>, OutgoingMessages) Post(Job job, JobScene scene, IReadOnlyList<(Guid Id, string Text)> notices,
        List<IMartenOp> ops, DateTimeOffset now)
    {
        if (notices.Count == 0 || JobRuns.WhyPause(job, scene.Owner, scene.Agent, scene.Room) is not null) return (ops, []);

        var place = scene.Room!;
        var open = scene.Briefs is { Aggregate: { Closed: false } } ? scene.Briefs : null;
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
