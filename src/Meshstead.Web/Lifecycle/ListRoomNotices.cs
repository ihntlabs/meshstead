using System.Security.Claims;
using Marten;
using Meshstead.Rooms;
using Meshstead.Web.Auth;
using Meshstead.Web.Chat;
using Wolverine.Http;

namespace Meshstead.Web.Lifecycle;

/// <summary>One line of a room's notices, ids read as names: a person no longer in the org reads "Someone".</summary>
public sealed record RoomNoticeView(DateTimeOffset At, RoomEventKind Kind, string ActorName, string? SubjectName);

public static class ListRoomNoticesEndpoint
{
    /// <summary>
    /// A room's notices, newest first, at most 50, for someone in it (404 otherwise). The names are filled in from the
    /// org at read time; a person no longer in the org reads <c>Someone</c>.
    /// </summary>
    [WolverineGet("/api/rooms/{roomId}/notices")]
    public static async Task<IReadOnlyList<RoomNoticeView>?> Get(Guid roomId, ClaimsPrincipal user, IQuerySession session, CancellationToken ct)
    {
        var caller = await session.LoadCallerAsync(user, ct);
        if (await session.MemberRoomAsync(roomId, caller, ct) is null) return null;

        var names = await AuthorNames.LoadAsync(session, caller.OrgId, ct);
        var notices = await session.Query<RoomNotice>()
            .Where(n => n.RoomId == roomId)
            .OrderByDescending(n => n.At)
            .Take(50)
            .ToListAsync(ct);
        return notices.Select(n => new RoomNoticeView(n.At, n.Kind, names.Person(n.Actor), n.Subject is { } s ? names.Person(s) : null)).ToList();
    }
}
