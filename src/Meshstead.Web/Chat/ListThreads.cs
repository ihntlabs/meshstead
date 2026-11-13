using System.Security.Claims;
using Marten;
using Meshstead.Addressing;
using Meshstead.Rooms;
using Meshstead.Web.Auth;
using Meshstead.Web.Lifecycle;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public static class ListThreadsEndpoint
{
    /// <summary>The room's open chats, newest first. The caller's hidden chats are left out; <c>?hidden=true</c> answers only those.</summary>
    [WolverineGet("/api/rooms/{roomId}/threads")]
    public static async Task<IReadOnlyList<ThreadView>?> Get(Guid roomId, ClaimsPrincipal user, IQuerySession session, EngagementSettings engagement,
        TimeProvider clock, CancellationToken ct, bool hidden = false)
    {
        var caller = await session.LoadCallerAsync(user, ct);
        if (await session.MemberRoomAsync(roomId, caller, ct) is not { } room) return null;
        var now = clock.GetUtcNow();
        // A closed chat is being deleted: it is gone to everyone.
        var threads = await session.Query<ConversationThread>()
            .Where(t => t.RoomId == roomId && t.ClosedAt == null)
            .OrderByDescending(t => t.StartedAt)
            .ToListAsync(ct);
        // Hiding is per person: only the caller's own preferences keep a chat out of the list.
        var hiddenIds = await session.Query<HiddenThread>()
            .Where(h => h.PersonId == caller.Id)
            .Select(h => h.ThreadId)
            .ToListAsync(ct);
        var hiddenSet = hiddenIds.ToHashSet();
        var views = new List<ThreadView>(threads.Count);
        foreach (var t in threads)
        {
            if (hidden != hiddenSet.Contains(t.Id)) continue;
            views.Add(new ThreadView(t.Id, t.Title, t.StartedAt, ListeningView.For(t, room, engagement, now),
                ThreadDeleteAuthority.CanDelete(caller, room, await ThreadStarter.OfAsync(session, t, ct))));
        }
        return views;
    }
}
