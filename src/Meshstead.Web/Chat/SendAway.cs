using System.Security.Claims;
using Marten;
using Meshstead.Rooms;
using Wolverine;
using Meshstead.Web.Auth;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public static class SendAwayEndpoint
{
    /// <summary>Anyone in the room can send a listening agent away. Idempotent; posts nothing into the thread.</summary>
    [WolverinePost("/api/threads/{threadId}/agents/{agentId}/send-away")]
    public static async Task<(IResult, OutgoingMessages)> Post(Guid threadId, string agentId, ClaimsPrincipal user, IDocumentSession session, TimeProvider clock, CancellationToken ct)
    {
        var none = new OutgoingMessages();
        var caller = await session.LoadCallerAsync(user, ct);
        if (await session.MemberThreadAsync(threadId, caller, ct) is null) return (Results.NotFound(), none);

        var stream = await session.Events.FetchForExclusiveWriting<ConversationThread>(threadId, ct);
        // Closed (deleted) between the gate and the lock: it takes no write, and answers as a thread that is gone.
        if (stream.Aggregate is not { Closed: false } thread) return (Results.NotFound(), none);
        if (!thread.Engaged.ContainsKey(agentId)) return (Results.NoContent(), none);

        stream.AppendOne(new AgentDisengaged(agentId, DisengageReason.Dismissed, caller.Id, clock.GetUtcNow()));
        return (Results.NoContent(), new OutgoingMessages { new EngagementChanged(threadId) });
    }
}
