using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Chat;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Lifecycle;

/// <summary>One line of a room's notices, ids read as names: a person no longer in the org reads "Someone".</summary>
public sealed record RoomNoticeView(DateTimeOffset At, RoomEventKind Kind, string ActorName, string? SubjectName, int? RetentionDays = null);

public static class ListRoomNoticesEndpoint
{
    /// <summary>
    /// The member gate (<see cref="RoomAccess.MemberAsync"/>): a continue for someone in the room, otherwise a 404 problem with the
    /// fixed RFC body. The caller is the caller middleware's (<c>[NotBody] Person caller</c>).
    /// </summary>
    public static Task<(ProblemDetails, Room?)> LoadAsync(Guid roomId, [NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.MemberAsync(roomId, caller, ct);

    /// <summary>
    /// A room's notices, newest first, at most 50, for someone in it (a 404 problem otherwise, from <see cref="LoadAsync"/>). The names
    /// are filled in from the org at read time; a person no longer in the org reads <c>Someone</c>.
    /// </summary>
    [WolverineGet("/api/rooms/{roomId}/notices")]
    public static async Task<IReadOnlyList<RoomNoticeView>> Get([NotBody] Room room, [NotBody] Person caller, IQuerySession session, CancellationToken ct)
    {
        var names = await AuthorNames.LoadAsync(session, caller.OrgId, ct);
        var notices = await session.Query<RoomNotice>()
            .Where(n => n.RoomId == room.Id)
            .OrderByDescending(n => n.At)
            .Take(50)
            .ToListAsync(ct);
        return notices.Select(n => new RoomNoticeView(n.At, n.Kind, names.Person(n.Actor), n.Subject is { } s ? names.Person(s) : null, n.RetentionDays)).ToList();
    }
}
