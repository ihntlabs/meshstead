using System.Security.Claims;
using Marten;
using Porchlight.Addressing;
using Porchlight.Rooms;
using Porchlight.Web.Auth;
using Wolverine.Http;

namespace Porchlight.Web.Chat;

public static class ListThreadsEndpoint
{
    [WolverineGet("/api/rooms/{roomId}/threads")]
    public static async Task<IReadOnlyList<ThreadView>?> Get(Guid roomId, ClaimsPrincipal user, IQuerySession session, EngagementSettings engagement,
        TimeProvider clock, CancellationToken ct)
    {
        var caller = await session.LoadCallerAsync(user, ct);
        if (await session.MemberRoomAsync(roomId, caller, ct) is not { } room) return null;
        var now = clock.GetUtcNow();
        var threads = await session.Query<ConversationThread>()
            .Where(t => t.RoomId == roomId)
            .OrderByDescending(t => t.StartedAt)
            .ToListAsync(ct);
        return threads.Select(t => new ThreadView(t.Id, t.Title, t.StartedAt, ListeningView.For(t, room, engagement, now))).ToList();
    }
}
