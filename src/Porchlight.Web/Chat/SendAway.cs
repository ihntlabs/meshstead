using System.Security.Claims;
using Marten;
using Porchlight.Rooms;
using Wolverine;
using Porchlight.Web.Auth;
using Wolverine.Http;

namespace Porchlight.Web.Chat;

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
        if (stream.Aggregate?.Engaged.ContainsKey(agentId) != true) return (Results.NoContent(), none);

        stream.AppendOne(new AgentDisengaged(agentId, DisengageReason.Dismissed, caller.Id, clock.GetUtcNow()));
        return (Results.NoContent(), new OutgoingMessages { new EngagementChanged(threadId) });
    }
}
