using System.Globalization;
using JasperFx.Events;
using Marten;
using Meshstead.Agents;
using Meshstead.Delivery;
using Meshstead.Messages;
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
/// <see cref="Sources"/> (Task 8b): the owner's outages with the agent of the sites a check reads, read only for a check's answer
/// (<c>CheckDoneHandler</c>); null everywhere else.
/// </summary>
public sealed record JobScene(Organization? Org, Person? Owner, AgentDefinition? Agent, Room? Room, IEventStream<ConversationThread>? Briefs,
    JobOutage? Outage, IReadOnlyList<JobOutage>? Sources = null)
{
    /// <summary>
    /// The job's scene. The documents are read in one round trip (skill wolverine-handlers-a-frame-architecture, "A-Frame with query
    /// specifications"); the room's Briefs chat is then locked, and the outage read under that lock. The outage is the owner's with the
    /// job's agent, whose notices go to that same chat, so every writer of one outage holds that chat's lock (or, with no chat yet, writes
    /// the room's version when its notice makes one). Only the owner's own private room is read, so a notice can go nowhere else.
    /// With <paramref name="sources"/> (the hosts a check reads), those sites' outages are read too, under the same lock.
    /// </summary>
    public static async Task<JobScene> LoadAsync(IDocumentSession session, Job job, CancellationToken ct, IReadOnlyCollection<string>? sources = null)
    {
        var batch = session.CreateBatchQuery();
        var org = batch.Load<Organization>(job.OrgId);
        var owner = batch.Load<Person>(job.Owner);
        var agent = batch.Load<AgentDefinition>(job.Agent);
        var room = AgentId.TryParse(job.Agent, out var agentId) ? batch.Load<Room>(job.EffectiveRoomId(agentId)) : null;
        await batch.Execute(ct);

        var place = room is null ? null : await room;
        // Idiom deviation: the chat's stream id comes from a loaded document (the room's BriefsThreadId), so [WriteAggregate] cannot name
        // it; it is locked here, as RunJob's Load and PostMessage's Post lock theirs.
        var briefs = place?.BriefsThreadId is { } id ? await session.Events.FetchForExclusiveWriting<ConversationThread>(id, ct) : null;
        // Idiom deviation: the outage's id is derived from the job's owner and agent (JobIds.OutageId), not carried by the message, so
        // [Entity] cannot name it; it is read by hand, after the lock above. The sites' outages likewise (their hosts come from the job).
        var outage = await session.LoadAsync<JobOutage>(JobIds.OutageId(job.Owner, job.Agent, JobOutageCauses.Model), ct);
        IReadOnlyList<JobOutage>? sites = sources is null ? null
            : await session.LoadManyAsync<JobOutage>(ct, [.. sources.Distinct(StringComparer.Ordinal).Select(h => JobIds.OutageId(job.Owner, job.Agent, JobOutageCauses.Source(h)))]);
        return new JobScene(await org, await owner, await agent, place, briefs, outage, sites);
    }
}

/// <summary>
/// What a job's check said went wrong (Task 8b), for <see cref="JobFailures.Failed"/>: whose fault it was (<see cref="JobFault.Own"/>, or
/// <see cref="JobFault.Outage"/>), the plain sentence that says what (<paramref name="Problem"/>), and for a site that was down its host
/// (<paramref name="Source"/>), whose own outage it counts toward. A check that could not be run at all is the owner's outage with the agent.
/// </summary>
public sealed record CheckFailure(JobFault Fault, string Problem, string? Source = null);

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
        JobRuns.AgentLeft => "Its agent is no longer in the private chat.",
        JobRuns.OwnerLeftRoom => "The person it runs for is no longer in its private chat with the agent.",
        JobRuns.RoomArchived => "Its private chat is archived.",
        JobRuns.SharedAgentLeft => "Its agent is no longer in the shared room.",
        JobRuns.SharedOwnerLeftRoom => "The person it runs for is no longer in the shared room.",
        JobRuns.SharedRoomArchived => "Its shared room is archived.",
        JobRuns.SharedRoomLeft => "Its shared room is gone.",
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
    /// <para>A check that failed (<paramref name="check"/>, Task 8b) says whose fault it was, unless the job's world says first (the switch,
    /// or its owner, agent or chat gone): its own fault is counted as any is, with its problem; a site that was down opens or joins that
    /// site's outage (<see cref="JobOutageCauses.Source"/>), with that site's notice; a check that could not run, the owner's outage.</para>
    /// </summary>
    public static (List<IMartenOp>, OutgoingMessages) Failed(Job job, string lead, DateTimeOffset ranAt, JobScene scene, DateTimeOffset now,
        CheckFailure? check = null, long tokensUsed = 0)
    {
        var runId = job.Run!.RunId;
        var (fault, problem) = FaultOf(job, scene);
        // A check's own fault is only counted (five in a row pause the job); a world fault (Task 6) pauses it at its very next run. So only
        // a check's says how many it has been.
        var counted = false;
        if (check is not null && fault == JobFault.Outage)
        {
            counted = check.Fault == JobFault.Own;
            fault = check.Fault;
            // The job's own fault names its problem where any own fault does; a site's or the sandbox's goes with the lead.
            if (fault == JobFault.Own) problem = check.Problem;
            else lead = $"{lead} {check.Problem}";
        }
        if (fault == JobFault.Own && ++job.FaultStreak >= PauseAfter)
            JobChanges.Pause(job, by: null, $"Paused after {PauseAfter} failures in a row: {problem} It won't run unless it is resumed.");

        List<(Guid Id, string Text)> notices = [];
        Guid? messageId = null;
        Guid? asSetReminderId = null;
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
            // A one-time job has at most the ladder's tries and its own, so a check's fault there says which try it was, never "five in a row".
            error = counted ? $"{lead} {problem} It will be tried again in {Words(wait)}. That was try {job.Attempt} of {Ladder.Count + 1}."
                : fault == JobFault.Own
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
            asSetReminderId = id;
            error = $"It couldn't run after {tries} tries, so it was posted as it was set.";
        }
        else
        {
            var next = job.State != JobState.On || JobRuns.IsSpent(job) ? JobRuns.WhatNext(job) : fault switch
            {
                JobFault.Switch => "The job runs again at its next time after they are turned back on.",
                JobFault.Own when counted => InARow(job),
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
        List<IMartenOp> ops = [];
        var site = check?.Source;
        var cause = site is null ? JobOutageCauses.Model : JobOutageCauses.Source(site);
        var outage = site is null ? scene.Outage : scene.Sources?.FirstOrDefault(o => o.Cause == cause);
        var openedOutage = fault == JobFault.Outage && Open(job, outage, cause, now, ops);
        if (openedOutage)
            notices.Insert(0, (JobIds.NoticeId(runId, "outage"), site is null ? Opened(job.Name) : SiteDown(site, job, now)));

        var roomId = scene.Room?.Id ?? (AgentId.TryParse(job.Agent, out var agentId) ? job.EffectiveRoomId(agentId) : (Guid?)null);
        var openBriefsId = scene.Briefs is { Aggregate: { Closed: false } } b ? b.Id : (Guid?)null;
        var threadId = job.Run?.ThreadId
            ?? openBriefsId
            ?? (notices.Count > 0 && JobRuns.WhyPause(job, scene.Owner, scene.Agent, scene.Room) is null
                ? JobIds.BriefsThreadId(notices[0].Id)
                : scene.Room?.BriefsThreadId);
        JobRuns.Close(job, JobOutcomes.Failed, ranAt, messageId, error, now,
            roomId: roomId, threadId: threadId, turnId: job.Run?.TurnId, tokensUsed: tokensUsed, endedAt: now);

        var (resultOps, outgoing) = Post(job, scene.Owner, scene.Agent, scene.Room, scene.Briefs, notices, ops, now, asSetReminderId: asSetReminderId);
        if (job.OrgId != Guid.Empty)
        {
            if (openedOutage)
            {
                outgoing.Add(new SendAdminOperationalAlert(
                    job.OrgId,
                    $"job-outage:{cause}",
                    $"Scheduled job outage: {job.Name}",
                    $"A scheduled job ({job.Name}) encountered an outage ({cause}): {error}"));
            }
            else if (fault == JobFault.Own && job.State == JobState.Paused)
            {
                outgoing.Add(new SendAdminOperationalAlert(
                    job.OrgId,
                    $"job-paused:{job.Id:N}",
                    $"Scheduled job paused: {job.Name}",
                    $"Scheduled job '{job.Name}' was automatically paused after repeated failures: {error}"));
            }
        }
        return (resultOps, outgoing);
    }

    /// <summary>
    /// A run that did its work (it posted, or had nothing to say): the job's faults in a row start again, and an open outage that this
    /// job failed in closes, with the one "working again" notice. A job that never failed in it does not close it: the jobs that did may
    /// still be failing. With the scene of a check's answer, each site outage this job failed in closes too (<see cref="SitesAnswered"/>).
    /// <paramref name="output"/> is a job with no instruction's check output (Task 8b), posted before any notice, in the same chat.
    /// </summary>
    public static (List<IMartenOp>, OutgoingMessages) Worked(Job job, Guid runId, JobScene scene, DateTimeOffset now,
        (Guid Id, string Text)? output = null)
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
        CloseSites(job, runId, scene, ops, notices);
        return Post(job, scene.Owner, scene.Agent, scene.Room, scene.Briefs, notices, ops, now, output);
    }

    /// <summary>
    /// A check that fetched every page it reads (Task 8b), whose run goes on to its turn: each site outage this job failed in closes, with
    /// its one notice. The run's own end (<see cref="Worked"/> or <see cref="Failed"/>) comes with its turn.
    /// </summary>
    public static (List<IMartenOp>, OutgoingMessages) SitesAnswered(Job job, Guid runId, JobScene scene, DateTimeOffset now)
    {
        List<IMartenOp> ops = [];
        List<(Guid, string)> notices = [];
        CloseSites(job, runId, scene, ops, notices);
        return Post(job, scene.Owner, scene.Agent, scene.Room, scene.Briefs, notices, ops, now);
    }

    /// <summary>Closes each open site outage of <paramref name="scene"/> that <paramref name="job"/> failed in, with its notice.</summary>
    private static void CloseSites(Job job, Guid runId, JobScene scene, List<IMartenOp> ops, List<(Guid, string)> notices)
    {
        foreach (var site in scene.Sources ?? [])
        {
            if (site is not { Since: not null } || !site.Jobs.Contains(job.Id)) continue;
            site.Since = null;
            site.Jobs = [];
            ops.Add(MartenOps.Update(site));
            var host = JobOutageCauses.HostOf(site.Cause);
            notices.Add((JobIds.NoticeId(runId, "answers-again:" + host), $"{host} answers again: {job.Name} read it."));
        }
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

    /// <summary>
    /// A run skipped (or stopped mid-run) because a hard spend cap is active: one plain-copy notice per UTC day,
    /// zero fault-streak increment, zero retry-ladder burn, and zero <see cref="JobOutage"/> opened.
    /// </summary>
    public static (List<IMartenOp>, OutgoingMessages) OverSpendCap(Job job, JobLast? before, Guid runId, string reason, Person? owner,
        AgentDefinition? agent, Room? room, IEventStream<ConversationThread>? briefs, List<IMartenOp> ops, DateTimeOffset now)
    {
        var expectedError = JobRuns.OverSpendCap(job, reason);
        if (before is { Outcome: JobOutcomes.OverBudget } last
            && last.RanAt.UtcDateTime.Date == now.UtcDateTime.Date
            && string.Equals(last.Error, expectedError, StringComparison.Ordinal))
        {
            return (ops, []);
        }
        var text = JobRuns.IsSpent(job)
            ? $"{job.Name}: {reason} A one-time job isn't run again; make a new one to run it."
            : $"{job.Name}: {reason}";
        return Post(job, owner, agent, room, briefs, [(JobIds.NoticeId(runId, "spend-cap"), text)], ops, now);
    }

    // No promise of a later note: an outage that nothing closes (its only job finished, or was paused) goes stale without one.
    private static string Opened(string name) =>
        $"Scheduled jobs here couldn't run just now, starting with {name}. Each is tried again at its next time.";

    /// <summary>
    /// A site's outage opens: the site, since when (on the owner's clock, in the job's zone), and what happens next. Each job that reads
    /// it is tried again at its own next time, a one-shot on its ladder (its last run says when).
    /// </summary>
    private static string SiteDown(string host, Job job, DateTimeOffset now)
    {
        var local = TimeZoneInfo.TryFindSystemTimeZoneById(job.TimeZone, out var zone) ? TimeZoneInfo.ConvertTime(now, zone) : now;
        return $"{host} has been unreachable since {local:HH:mm}, so {job.Name} couldn't check it. Each job that reads it is tried again at its next time.";
    }

    /// <summary>How many of a job's own faults in a row there have been, below the count that pauses it, and what that count does.</summary>
    private static string InARow(Job job) => job.FaultStreak == 1
        ? $"That is its first failure in a row; at {PauseAfter} in a row the job is paused."
        : $"That is {job.FaultStreak} failures in a row; at {PauseAfter} in a row the job is paused.";

    private static string Words(TimeSpan wait) =>
        wait.TotalHours >= 1 ? $"{wait.TotalHours:0} hours" : $"{wait.TotalMinutes:0} minutes";

    /// <summary>
    /// Opens the owner's outage with the job's agent, or adds the job to the open one. Returns whether this opened it (and so posts its
    /// notice). An outage open longer than <see cref="OutageGoesStale"/> counts as closed: it opens again, with a new start. The first
    /// outage is an insert and every later write a version-checked update; with the chat's lock (<see cref="JobScene.LoadAsync"/>) that
    /// makes one open per outage.
    /// </summary>
    private static bool Open(Job job, JobOutage? outage, string cause, DateTimeOffset now, List<IMartenOp> ops)
    {
        if (outage is null)
        {
            ops.Add(MartenOps.Insert(new JobOutage
            {
                Id = JobIds.OutageId(job.Owner, job.Agent, cause), Owner = job.Owner, Agent = job.Agent,
                Cause = cause, Since = now, Jobs = [job.Id],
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
    /// <paramref name="output"/>, when given, is a job with no instruction's check output (Task 8b), posted first as an output post
    /// (<see cref="JobPart.Output"/>, outside content wherever it is read), in the same chat.
    /// </summary>
    internal static (List<IMartenOp>, OutgoingMessages) Post(Job job, Person? owner, AgentDefinition? agent, Room? room,
        IEventStream<ConversationThread>? briefs, IReadOnlyList<(Guid Id, string Text)> notices, List<IMartenOp> ops, DateTimeOffset now,
        (Guid Id, string Text)? output = null, Guid? asSetReminderId = null)
    {
        List<(Guid Id, string Text, JobPart Part, bool IsAsSet)> all = [];
        if (output is { } o) all.Add((o.Id, o.Text, JobPart.Output, false));
        all.AddRange(notices.Select(n => (n.Id, n.Text, JobPart.Notice, asSetReminderId is { } r && n.Id == r)));
        if (all.Count == 0 || JobRuns.WhyPause(job, owner, agent, room) is not null) return (ops, []);

        var place = room!;
        var open = briefs is { Aggregate: { Closed: false } } ? briefs : null;
        // A new chat is named for the first post, so a retried write makes the same one and two writers' chats never share an id.
        var threadId = open?.Id ?? JobIds.BriefsThreadId(all[0].Id);
        object[] posted =
        [
            .. all.Select(n => new MessagePosted(n.Id, threadId, place.Id, place.OrgId, AuthorKind.Job, job.Id.ToString(), n.Text,
                // A check's output is scoped by the one rule for it (JobChecks.OutputScope), as its kept artifact is; a notice, by its room.
                (n.Part == JobPart.Output ? JobChecks.OutputScope(job) : Scope.Room(new RoomId(place.Id))).ToString(), now, null,
                Job: new JobPost(n.Part, job.Owner, job.Name, SharedRoom: job.TargetRoomId is not null),
                OffRecord: open?.Aggregate?.OffRecord == true)),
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
        foreach (var (id, _, part, isAsSet) in all)
        {
            messages.Add(new BroadcastMessage(id, threadId));
            var kind = part == JobPart.Output || isAsSet ? DeliveryKind.JobPost : DeliveryKind.JobNotice;
            messages.Add(new RequestDelivery(place.OrgId, job.Owner, place.Id, threadId, $"msg:{id:N}", kind,
                MessageId: id, JobId: job.Id, IsAsSetReminder: isAsSet));
        }
        return (ops, messages);
    }
}
