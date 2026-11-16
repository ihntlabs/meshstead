using Marten;
using Microsoft.AspNetCore.Authorization;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Chat;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Lifecycle;

/// <summary>A chat as an admin who may not be in its room picks it: no title, nothing it says, only when, who and how many.</summary>
public sealed record AdminThreadRow(Guid Id, DateTimeOffset StartedAt, Guid? StartedBy, int Messages);

public static class AdminRoomThreadsEndpoint
{
    /// <summary>
    /// The managed-room gate (<see cref="RoomAccess.ManagedAsync"/>): a shared room of the caller's org that is not being
    /// deleted. The caller is an admin (the policy on <see cref="Get"/>), and an admin is allowed in whether or not they are in
    /// the room, so the only answer that is ever given here is a 404 problem (the fixed RFC body), for a private room, one in another
    /// org, one being deleted or one that does not exist (the gate's 403 is for a member who is no admin, and the policy refuses them
    /// first). The caller is the caller middleware's (<c>[NotBody] Person caller</c>).
    /// </summary>
    public static Task<(ProblemDetails, Room?)> LoadAsync(Guid roomId, [NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.ManagedAsync(roomId, caller, ct);

    /// <summary>
    /// A shared room's open chats, newest first, for an admin of its org whether or not they are in it. No title: an admin
    /// picks a chat to delete without reading it. The messages of all of them are counted in one query.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/rooms/{roomId}/threads")]
    public static async Task<IReadOnlyList<AdminThreadRow>> Get([NotBody] Room room, IQuerySession session, IConversationReader reader,
        CancellationToken ct)
    {
        var threads = await session.Query<ConversationThread>()
            .Where(t => t.RoomId == room.Id && t.ClosedAt == null)
            .OrderByDescending(t => t.StartedAt)
            .ToListAsync(ct);
        var counts = await reader.CountMessagesAsync([.. threads.Select(t => t.Id)], ct);
        var rows = new List<AdminThreadRow>(threads.Count);
        // The starter stays a read per chat, but only for a chat stored before the snapshot held it: ThreadStarter.OfAsync
        // reads the stream's first event only then, and a snapshot that has StartedBy costs nothing.
        foreach (var t in threads)
            rows.Add(new AdminThreadRow(t.Id, t.StartedAt, await ThreadStarter.OfAsync(session, t, ct), counts[t.Id]));
        return rows;
    }
}
