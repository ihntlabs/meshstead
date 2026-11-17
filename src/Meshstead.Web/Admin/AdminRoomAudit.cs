using Marten;
using Microsoft.AspNetCore.Authorization;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Auth;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

/// <summary>
/// One room change as the audit list answers it: ids, the kind and the time, never a name. A copy of <see cref="RoomAudit"/>
/// that is the wire's own, so a field added to the stored document reaches no client until it is added here.
/// </summary>
public sealed record RoomAuditRow(Guid Id, Guid OrgId, Guid RoomId, RoomEventKind Kind, Guid Actor, Guid? Subject, DateTimeOffset At)
{
    public static RoomAuditRow Of(RoomAudit a) => new(a.Id, a.OrgId, a.RoomId, a.Kind, a.Actor, a.Subject, a.At);
}

public static class AdminRoomAuditEndpoint
{
    /// <summary>
    /// The org's room changes, newest first, at most 200: ids only, never a name. Kept after the room is deleted. The caller is the
    /// caller middleware's (<c>[NotBody] Person caller</c>).
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/room-audit")]
    public static async Task<IReadOnlyList<RoomAuditRow>> Get([NotBody] Person caller, IQuerySession session, CancellationToken ct)
    {
        var audits = await session.Query<RoomAudit>()
            .Where(a => a.OrgId == caller.OrgId)
            .OrderByDescending(a => a.At)
            .Take(200)
            .ToListAsync(ct);
        return [.. audits.Select(RoomAuditRow.Of)];
    }
}
