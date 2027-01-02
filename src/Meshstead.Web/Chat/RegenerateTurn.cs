using Marten;
using Meshstead.Agents;
using Meshstead.Artifacts;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Turns;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public enum RegenerateOutcome { InPlace, Branched }

public sealed record RegenerateTurnResult(
    RegenerateOutcome Outcome,
    Guid ThreadId,
    Guid TurnId,
    Guid? SupersededMessageId = null,
    string? BranchTitle = null,
    Guid? BranchedFromThreadId = null,
    Guid? BranchedFromMessageId = null);

public static class RegenerateTurnEndpoint
{
    public const string InvalidStatusTitle = "Only a completed, failed, or stopped turn can be regenerated.";
    public const string MissingTriggerTitle = "The original message is no longer available.";
    public const string BoardCardTitle = "Board card turns cannot be regenerated from chat.";
    public const string MissingAgentTitle = "The agent is no longer available.";

    /// <summary>Member gate (<see cref="RoomAccess.MemberOfThreadAsync"/>) declared before <see cref="Validate"/> so non-members always receive 404.</summary>
    public static Task<(ProblemDetails, ConversationThread?, Room?)> LoadAsync(
        Guid threadId,
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct) =>
        session.MemberOfThreadAsync(threadId, caller, ct);

    /// <summary>Refuses archived rooms with 409.</summary>
    public static ProblemDetails Validate([NotBody] Room room) =>
        room.Archived ? Refusals.Conflict(RoomAccess.ArchivedTitle) : WolverineContinue.NoProblems;

    /// <summary>
    /// Regenerates a completed, failed, or stopped agent turn for its original speaker.
    /// When the turn answers the tail of the thread, supersedes the prior attempt in place (202 Accepted).
    /// When later non-superseded messages follow its trigger group, branches from the trigger into a new linked thread (201 Created).
    /// </summary>
    [WolverinePost("/api/threads/{threadId}/turns/{turnId}/regenerate")]
    public static async Task<(IResult, OutgoingMessages)> Post(
        Guid threadId,
        Guid turnId,
        [NotBody] ConversationThread preLockThread,
        [NotBody] Room preLockRoom,
        [NotBody] Person caller,
        IDocumentSession session,
        IOrgSnapshotSource snapshots,
        IArtifactFileStore files,
        ArtifactSettings artifactSettings,
        TurnSettings turnSettings,
        TimeProvider clock,
        CancellationToken ct)
    {
        var sourceTurn = await session.LoadAsync<TurnRecord>(turnId, ct);
        if (sourceTurn is null || sourceTurn.ThreadId != threadId)
            return (TypedResults.Problem(Refusals.NotFound()), []);

        var trigger = await session.LoadAsync<MessageRecord>(sourceTurn.TriggerMessageId, ct);
        if (trigger is null || trigger.ThreadId != threadId || trigger.SupersededAt is not null)
            return (TypedResults.Problem(Refusals.Conflict(MissingTriggerTitle)), []);

        if (SpeakerOf(trigger) != caller.Id)
            return (TypedResults.Problem(Refusals.NotFound()), []);

        if (trigger.BoardCardId is not null)
            return (TypedResults.Problem(Refusals.Conflict(BoardCardTitle)), []);

        if (!IsRegenerableStatus(sourceTurn))
            return (TypedResults.Problem(Refusals.Conflict(InvalidStatusTitle)), []);

        if (!AgentId.TryParse(sourceTurn.Agent, out var agentId))
            return (TypedResults.Problem(Refusals.Conflict(MissingAgentTitle)), []);

        var preAgent = await session.LoadAsync<AgentDefinition>(sourceTurn.Agent, ct);
        if (preAgent is null
            || preAgent.OrgId != caller.OrgId
            || preAgent.ArchivedAt is not null
            || !preLockRoom.Agents.Contains(sourceTurn.Agent, StringComparer.Ordinal)
            || (preAgent.OwnerPersonId is { } preOwner && preOwner != caller.Id))
        {
            return (TypedResults.Problem(Refusals.Conflict(MissingAgentTitle)), []);
        }

        var preAccessible = await ThreadPosting.AccessibleRoomAgentsAsync(session, preLockRoom, caller, ct);
        if (preAccessible is null || !preAccessible.Contains(sourceTurn.Agent))
            return (TypedResults.Problem(Refusals.Conflict(MissingAgentTitle)), []);

        var org = await snapshots.GetAsync(new OrgId(caller.OrgId), ct);
        var now = clock.GetUtcNow();
        var reader = new MartenConversationReader(session);
        var preLockRoomAudience = preLockRoom.People.Select(p => new PersonId(p)).ToHashSet();

        var preTail = await reader.ReadTailShapeAsync(new ThreadId(threadId), trigger.Version, ct);
        var preIsTail = preTail.All(m => m.AuthorKind == AuthorKind.Agent && m.InReplyTo == trigger.Id);

        BranchPlan? plan = null;
        if (!preIsTail)
        {
            var (prepProblem, prepared) = await ThreadBrancher.PrepareBranchUpToMessageAsync(
                session,
                reader,
                files,
                artifactSettings,
                preLockThread,
                preLockRoom,
                caller,
                org,
                trigger,
                requestedTitle: null,
                ThreadBrancher.PrivateRegenerateRefusal,
                now,
                ct);
            if (!ReferenceEquals(prepProblem, WolverineContinue.NoProblems) || prepared is null)
                return (TypedResults.Problem(prepProblem), []);
            plan = prepared;
        }

        try
        {
            var stream = await session.Events.FetchForExclusiveWriting<ConversationThread>(threadId, ct);
            if (stream.Aggregate is not { Closed: false } lockedThread || lockedThread.OrgId != caller.OrgId)
            {
                await ThreadBrancher.AbortPlanAsync(plan, files);
                return (TypedResults.Problem(Refusals.NotFound()), []);
            }

            var currentRoom = await session.LoadAsync<Room>(lockedThread.RoomId, ct);
            if (currentRoom is not { Gone: false } || currentRoom.OrgId != caller.OrgId || !currentRoom.People.Contains(caller.Id))
            {
                await ThreadBrancher.AbortPlanAsync(plan, files);
                return (TypedResults.Problem(Refusals.NotFound()), []);
            }
            if (currentRoom.Archived)
            {
                await ThreadBrancher.AbortPlanAsync(plan, files);
                return (TypedResults.Problem(Refusals.Conflict(RoomAccess.ArchivedTitle)), []);
            }

            var agent = await session.LoadAsync<AgentDefinition>(sourceTurn.Agent, ct);
            if (agent is null
                || agent.OrgId != caller.OrgId
                || agent.ArchivedAt is not null
                || !currentRoom.Agents.Contains(sourceTurn.Agent, StringComparer.Ordinal)
                || (agent.OwnerPersonId is { } owner && owner != caller.Id))
            {
                await ThreadBrancher.AbortPlanAsync(plan, files);
                return (TypedResults.Problem(Refusals.Conflict(MissingAgentTitle)), []);
            }

            var accessibleAgents = await ThreadPosting.AccessibleRoomAgentsAsync(session, currentRoom, caller, ct);
            if (accessibleAgents is null || !accessibleAgents.Contains(sourceTurn.Agent))
            {
                await ThreadBrancher.AbortPlanAsync(plan, files);
                return (TypedResults.Problem(Refusals.Conflict(MissingAgentTitle)), []);
            }

            var afterTrigger = await reader.ReadTailShapeAsync(new ThreadId(threadId), trigger.Version, ct);
            var isTail = afterTrigger.All(m => m.AuthorKind == AuthorKind.Agent && m.InReplyTo == trigger.Id);

            if (isTail)
            {
                await ThreadBrancher.AbortPlanAsync(plan, files);
                plan = null;

                if (await ThreadBrancher.IsInFlightAsync(lockedThread, session, turnSettings, clock, ct))
                    return (TypedResults.Problem(Refusals.Conflict(ThreadBrancher.ActiveTurnRefusal)), []);

                var existingTurns = await session.Query<TurnRecord>()
                    .Where(t => t.ThreadId == threadId && t.TriggerMessageId == trigger.Id && t.Agent == sourceTurn.Agent)
                    .ToListAsync(ct);

                var latestTurn = existingTurns
                    .OrderByDescending(t => t.Status == TurnStatus.Queued ? 1 : 0)
                    .ThenByDescending(t => t.StartedAt ?? t.LastActivityAt ?? DateTimeOffset.MinValue)
                    .ThenByDescending(t => t.Id)
                    .FirstOrDefault() ?? sourceTurn;

                var regenTurnId = TurnIds.ForRegenerate(latestTurn.Id);
                for (var existing = await session.LoadAsync<TurnRecord>(regenTurnId.Value, ct);
                     existing is { Status: TurnStatus.Skipped };
                     existing = await session.LoadAsync<TurnRecord>(regenTurnId.Value, ct))
                {
                    regenTurnId = TurnIds.ForRegenerate(regenTurnId.Value);
                }

                TurnContext ctx;
                try
                {
                    ctx = TurnContextBuilder.Build(trigger, currentRoom, org, agentId, agentDefinition: agent, turnId: regenTurnId);
                }
                catch (InvalidOperationException ex)
                {
                    return (TypedResults.Problem(Refusals.Conflict(ex.Message)), []);
                }

                if (ctx.Speaker != new PersonId(caller.Id))
                    return (TypedResults.Problem(Refusals.NotFound()), []);

                if (await session.LoadAsync<TurnRecord>(regenTurnId.Value, ct) is { Status: not TurnStatus.Skipped })
                {
                    return (
                        TypedResults.Accepted(
                            $"/api/threads/{threadId}",
                            new RegenerateTurnResult(RegenerateOutcome.InPlace, threadId, regenTurnId.Value)),
                        []);
                }

                var forceEscalate = latestTurn.Escalated || sourceTurn.Escalated;
                var effort = trigger.ReasoningEffort ?? (!latestTurn.EffortAutoSelected ? latestTurn.ReasoningEffort : null);

                var callerAudience = new HashSet<PersonId> { new(caller.Id) };
                var activeShape = afterTrigger.LastOrDefault(m =>
                    m.AuthorKind == AuthorKind.Agent
                    && string.Equals(m.AuthorId, sourceTurn.Agent, StringComparison.Ordinal)
                    && m.InReplyTo == trigger.Id);
                var activeReply = activeShape is not null
                    ? await session.LoadAsync<MessageRecord>(activeShape.Id, ct)
                    : null;
                if (activeReply is not null && !VisibilityPolicy.UsableFor(callerAudience, activeReply.ToVisibility(), org))
                    activeReply = null;

                var toSupersede = existingTurns.Select(t => t.Id).ToHashSet();
                if (activeReply?.TurnId is { } replyTurnId)
                    toSupersede.Add(replyTurnId);

                foreach (var tid in toSupersede)
                {
                    if (!lockedThread.SupersededTurns.Contains(tid))
                    {
                        stream.AppendOne(new TurnSuperseded(
                            tid, threadId, currentRoom.Id, currentRoom.OrgId, caller.Id, now, SupersedeKind.Regenerate));
                    }
                }

                if (activeReply is not null)
                {
                    stream.AppendOne(new MessageSuperseded(
                        activeReply.Id, threadId, currentRoom.Id, currentRoom.OrgId, caller.Id, now, SupersedeKind.Regenerate));
                }

                if (lockedThread.Dismissed.Contains(sourceTurn.Agent) || !lockedThread.Engaged.ContainsKey(sourceTurn.Agent))
                    stream.AppendOne(new AgentEngaged(sourceTurn.Agent, caller.Id, trigger.Id, now));

                stream.AppendOne(new TurnQueued(regenTurnId.Value, sourceTurn.Agent, trigger.Id, TurnMode.Required));

                var outgoing = new OutgoingMessages();
                if (activeReply is not null)
                {
                    outgoing.Add(new BroadcastMessageSuperseded(
                        activeReply.Id, threadId, currentRoom.Id, currentRoom.OrgId, activeReply.Scope, SupersedeKind.Regenerate, regenTurnId.Value));
                }
                outgoing.Add(new RunTurn(
                    threadId,
                    trigger.Id,
                    sourceTurn.Agent,
                    TurnMode.Required,
                    latestTurn.NamedPlainly,
                    TurnId: regenTurnId.Value,
                    ReasoningEffort: effort,
                    ForceEscalate: forceEscalate));

                return (
                    TypedResults.Accepted(
                        $"/api/threads/{threadId}",
                        new RegenerateTurnResult(RegenerateOutcome.InPlace, threadId, regenTurnId.Value, SupersededMessageId: activeReply?.Id)),
                    outgoing);
            }

            // Path B: mid-thread branch from trigger and queue fresh turn on child branch.
            if (plan is null)
            {
                var (lateProblem, latePlan) = await ThreadBrancher.PrepareBranchUpToMessageAsync(
                    session,
                    reader,
                    files,
                    artifactSettings,
                    preLockThread,
                    preLockRoom,
                    caller,
                    org,
                    trigger,
                    requestedTitle: null,
                    ThreadBrancher.PrivateRegenerateRefusal,
                    now,
                    ct);
                if (!ReferenceEquals(lateProblem, WolverineContinue.NoProblems) || latePlan is null)
                    return (TypedResults.Problem(lateProblem), []);
                plan = latePlan;
            }

            var recheck = await ThreadBrancher.ValidateLockedAsync(
                session, preLockThread, lockedThread, currentRoom, preLockRoomAudience, plan, ct);
            if (!ReferenceEquals(recheck, WolverineContinue.NoProblems))
            {
                await ThreadBrancher.AbortPlanAsync(plan, files);
                return (TypedResults.Problem(recheck), []);
            }

            var newTriggerId = plan.IdMap[trigger.Id];
            var branchTurnId = TurnIds.ForTrigger(newTriggerId, sourceTurn.Agent);
            var branchEffort = trigger.ReasoningEffort ?? (!sourceTurn.EffortAutoSelected ? sourceTurn.ReasoningEffort : null);
            var branchForceEscalate = sourceTurn.Escalated;

            plan.InitialEvents.Add(new AgentEngaged(sourceTurn.Agent, caller.Id, newTriggerId, now));
            plan.InitialEvents.Add(new TurnQueued(branchTurnId.Value, sourceTurn.Agent, newTriggerId, TurnMode.Required));

            var branchOutgoing = new OutgoingMessages();
            ThreadBrancher.CommitBranch(session, stream, plan, currentRoom, caller.Id, now, branchOutgoing);
            branchOutgoing.Add(new RunTurn(
                plan.NewThreadId,
                newTriggerId,
                sourceTurn.Agent,
                TurnMode.Required,
                sourceTurn.NamedPlainly,
                TurnId: branchTurnId.Value,
                ReasoningEffort: branchEffort,
                ForceEscalate: branchForceEscalate));

            return (
                TypedResults.Created(
                    $"/api/threads/{plan.NewThreadId}",
                    new RegenerateTurnResult(
                        RegenerateOutcome.Branched,
                        plan.NewThreadId,
                        branchTurnId.Value,
                        BranchTitle: plan.BranchTitle,
                        BranchedFromThreadId: threadId,
                        BranchedFromMessageId: trigger.Id)),
                branchOutgoing);
        }
        catch
        {
            await ThreadBrancher.AbortPlanAsync(plan, files);
            throw;
        }
    }

    internal static bool IsRegenerableStatus(TurnRecord turn) =>
        turn.Status is TurnStatus.Completed or TurnStatus.Failed
        || (turn.Status == TurnStatus.Passed && string.Equals(turn.PassReason, StopReasons.Stopped, StringComparison.Ordinal));

    internal static Guid? SpeakerOf(MessageRecord trigger) => trigger switch
    {
        { AuthorKind: AuthorKind.Person } when Guid.TryParse(trigger.AuthorId, out var pid) => pid,
        { AuthorKind: AuthorKind.Job, Job: { Part: JobPart.Trigger } job } when Guid.TryParse(trigger.AuthorId, out _) => job.ActsFor,
        { AuthorKind: AuthorKind.Process, Process: { } proc } => proc.ActsFor,
        { AuthorKind: AuthorKind.Subagent, Subagent: { } sub } => sub.ActsFor,
        { AuthorKind: AuthorKind.Agent, ActsFor: { } actsFor } when AgentId.TryParse(trigger.AuthorId, out _) => actsFor,
        _ => null,
    };
}
