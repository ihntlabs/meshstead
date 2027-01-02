using Marten;
using Meshstead.Agents;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Turns;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public sealed record RetryTurnAccepted(Guid TurnId);

public static class RetryTurnEndpoint
{
    /// <summary>The member gate: a continue with the chat and its own room for someone in the chat's room, otherwise a 404.</summary>
    public static Task<(ProblemDetails, ConversationThread?, Room?)> LoadAsync(Guid threadId, [NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.MemberOfThreadAsync(threadId, caller, ct);

    /// <summary>Refuses archived rooms with 409.</summary>
    public static ProblemDetails Validate([NotBody] Room room) =>
        room.Archived ? Refusals.Conflict(RoomAccess.ArchivedTitle) : WolverineContinue.NoProblems;

    /// <summary>
    /// Retries a failed turn on behalf of its original speaker, creating a new deterministic retry turn id
    /// (<see cref="TurnIds.ForRetry"/>) while leaving the failed <see cref="TurnRecord"/> untouched.
    /// </summary>
    // Idiom deviation: FetchForExclusiveWriting runs inside Post rather than via [WriteAggregate] so LoadAsync's
    // MemberOfThreadAsync gate rejects unauthorized callers before acquiring the stream lock; closed-under-lock
    // returns ProblemDetails matching LoadAsync while success returns 202.
    [WolverinePost("/api/threads/{threadId}/turns/{turnId}/retry")]
    public static async Task<(IResult, OutgoingMessages)> Post(Guid threadId, Guid turnId, [NotBody] Person caller,
        IDocumentSession session, IOrgSnapshotSource snapshots, TimeProvider clock, CancellationToken ct)
    {
        var stream = await session.Events.FetchForExclusiveWriting<ConversationThread>(threadId, ct);
        if (stream.Aggregate is not { Closed: false } thread || thread.OrgId != caller.OrgId)
            return (TypedResults.Problem(Refusals.NotFound()), []);

        var currentRoom = await session.LoadAsync<Room>(thread.RoomId, ct);
        if (currentRoom is null || currentRoom.Gone || currentRoom.OrgId != caller.OrgId || !currentRoom.People.Contains(caller.Id))
            return (TypedResults.Problem(Refusals.NotFound()), []);
        if (currentRoom.Archived)
            return (TypedResults.Problem(Refusals.Conflict(RoomAccess.ArchivedTitle)), []);

        var failedTurn = await session.LoadAsync<TurnRecord>(turnId, ct);
        if (failedTurn is null || failedTurn.ThreadId != threadId)
            return (TypedResults.Problem(Refusals.NotFound()), []);

        var trigger = await session.LoadAsync<MessageRecord>(failedTurn.TriggerMessageId, ct);
        if (trigger is null || trigger.ThreadId != threadId)
            return (TypedResults.Problem(Refusals.Conflict("The original message is no longer available.")), []);

        // Check speaker ownership before TurnContextBuilder.Build so a non-speaker always receives 404
        // even if the original speaker has since left the room.
        Guid? speakerId = trigger switch
        {
            { AuthorKind: AuthorKind.Person } when Guid.TryParse(trigger.AuthorId, out var pid) => pid,
            { AuthorKind: AuthorKind.Job, Job: { Part: JobPart.Trigger } job } when Guid.TryParse(trigger.AuthorId, out _) => job.ActsFor,
            { AuthorKind: AuthorKind.Process, Process: { } proc } => proc.ActsFor,
            { AuthorKind: AuthorKind.Subagent, Subagent: { } sub } => sub.ActsFor,
            { AuthorKind: AuthorKind.Agent, ActsFor: { } actsFor } when AgentId.TryParse(trigger.AuthorId, out _) => actsFor,
            _ => null,
        };
        if (speakerId != caller.Id)
            return (TypedResults.Problem(Refusals.NotFound()), []);

        if (failedTurn.Status != TurnStatus.Failed)
            return (TypedResults.Problem(Refusals.Conflict("Only a failed turn can be retried.")), []);

        if (!AgentId.TryParse(failedTurn.Agent, out var agentId))
            return (TypedResults.Problem(Refusals.Conflict("The agent is no longer available.")), []);
        var agent = await session.LoadAsync<AgentDefinition>(failedTurn.Agent, ct);
        if (agent is null || agent.OrgId != caller.OrgId || agent.ArchivedAt is not null || (agent.OwnerPersonId is { } owner && owner != caller.Id))
            return (TypedResults.Problem(Refusals.Conflict("The agent is no longer available.")), []);

        var org = await snapshots.GetAsync(new OrgId(caller.OrgId), ct);
        var retryTurnId = TurnIds.ForRetry(turnId);

        TurnContext ctx;
        try
        {
            ctx = TurnContextBuilder.Build(trigger, currentRoom, org, agentId, agentDefinition: agent, turnId: retryTurnId);
        }
        catch (InvalidOperationException ex)
        {
            return (TypedResults.Problem(Refusals.Conflict(ex.Message)), []);
        }

        if (ctx.Speaker != new PersonId(caller.Id))
            return (TypedResults.Problem(Refusals.NotFound()), []);

        if (await session.LoadAsync<TurnRecord>(retryTurnId.Value, ct) is not null)
            return (TypedResults.Accepted($"/api/threads/{threadId}", new RetryTurnAccepted(retryTurnId.Value)), []);

        if (!thread.SupersededTurns.Contains(failedTurn.Id))
            stream.AppendOne(new TurnSuperseded(failedTurn.Id, threadId, currentRoom.Id, currentRoom.OrgId, caller.Id, clock.GetUtcNow(), SupersedeKind.Regenerate));
        // Apply(TurnQueued) updates LastQueued[agent], which may supersede a pending Optional turn for that agent.
        stream.AppendOne(new TurnQueued(retryTurnId.Value, failedTurn.Agent, failedTurn.TriggerMessageId, TurnMode.Required));
        return (TypedResults.Accepted($"/api/threads/{threadId}", new RetryTurnAccepted(retryTurnId.Value)),
            [new RunTurn(threadId, failedTurn.TriggerMessageId, failedTurn.Agent, TurnMode.Required, failedTurn.NamedPlainly, TurnId: retryTurnId.Value, ReasoningEffort: failedTurn.ReasoningEffort)]);
    }
}
