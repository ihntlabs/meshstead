using System.Security.Claims;
using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public static class SendAwayEndpoint
{
    /// <summary>The member gate (<see cref="RoomAccess.MemberOfThreadAsync"/>): a continue for someone in the chat's room, otherwise an empty 404.</summary>
    public static Task<(IResult, Room?, Person)> LoadAsync(Guid threadId, ClaimsPrincipal user, IQuerySession session, CancellationToken ct) =>
        session.MemberOfThreadAsync(threadId, user, ct);

    /// <summary>
    /// Anyone in the room can send a listening agent away. Idempotent; posts nothing into the thread. It takes the session
    /// because it locks the chat's stream (the gate has already decided): whether the agent is still listening is read
    /// under that lock, so two send-aways, or a send-away and a reply, cannot both act on the same state.
    /// </summary>
    [WolverinePost("/api/threads/{threadId}/agents/{agentId}/send-away")]
    public static async Task<(IResult, EngagementChanged?)> Post(Guid threadId, string agentId, [NotBody] Person caller, IDocumentSession session, TimeProvider clock, CancellationToken ct)
    {
        // Locked here, after the gate, not by [WriteAggregate(LoadStyle = Exclusive)]: that loads the stream before Load has decided, so a caller who may not send it away would take the chat's lock.
        var stream = await session.Events.FetchForExclusiveWriting<ConversationThread>(threadId, ct);
        // Closed (deleted) between the gate and the lock: it takes no write, and answers as a thread that is gone.
        if (stream.Aggregate is not { Closed: false } thread) return (Results.NotFound(), null);
        if (!thread.Engaged.ContainsKey(agentId)) return (Results.NoContent(), null);

        stream.AppendOne(new AgentDisengaged(agentId, DisengageReason.Dismissed, caller.Id, clock.GetUtcNow()));
        return (Results.NoContent(), new EngagementChanged(threadId));
    }
}
