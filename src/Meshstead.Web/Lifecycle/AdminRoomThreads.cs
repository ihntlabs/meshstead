using System.Security.Claims;
using Marten;
using Microsoft.AspNetCore.Authorization;
using Meshstead.Rooms;
using Meshstead.Web.Auth;
using Wolverine.Http;

namespace Meshstead.Web.Lifecycle;

/// <summary>A chat as an admin who may not be in its room picks it: no title, nothing it says, only when, who and how many.</summary>
public sealed record AdminThreadRow(Guid Id, DateTimeOffset StartedAt, Guid? StartedBy, int Messages);

public static class AdminRoomThreadsEndpoint
{
    /// <summary>
    /// A shared room's open chats, newest first, for an admin of its org whether or not they are in it (404 for a private
    /// room, one in another org or one being deleted). No title: an admin picks a chat to delete without reading it.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/rooms/{roomId}/threads")]
    public static async Task<IReadOnlyList<AdminThreadRow>?> Get(Guid roomId, ClaimsPrincipal user, IQuerySession session, IConversationReader reader,
        CancellationToken ct)
    {
        var caller = await session.LoadCallerAsync(user, ct);
        var room = await session.LoadAsync<Room>(roomId, ct);
        if (room is null || room.Gone || room.OrgId != caller.OrgId || room.Kind != RoomKind.Shared) return null;

        var threads = await session.Query<ConversationThread>()
            .Where(t => t.RoomId == roomId && t.ClosedAt == null)
            .OrderByDescending(t => t.StartedAt)
            .ToListAsync(ct);
        var rows = new List<AdminThreadRow>(threads.Count);
        foreach (var t in threads)
            rows.Add(new AdminThreadRow(t.Id, t.StartedAt, await ThreadStarter.OfAsync(session, t, ct), await reader.CountMessagesAsync(t.Id, ct)));
        return rows;
    }
}
