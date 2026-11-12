using System.Security.Claims;
using Marten;
using Meshstead.Circles;
using Meshstead.Rooms;
using Meshstead.Web.Auth;
using Wolverine.Http;

namespace Meshstead.Web.Chat;

public static class ListStandingApprovalsEndpoint
{
    /// <summary>How long a rule someone else took back is still listed, so its owner learns of it.</summary>
    public static readonly TimeSpan TakenBackFor = TimeSpan.FromDays(30);

    /// <summary>The caller's own standing rules, and nobody else's (<see cref="MyStandingApprovals"/>).</summary>
    [WolverineGet("/api/me/standing-approvals")]
    public static async Task<MyStandingApprovals> Get(ClaimsPrincipal user, IQuerySession session, TimeProvider clock, CancellationToken ct)
    {
        var caller = await session.LoadCallerAsync(user, ct);
        var since = clock.GetUtcNow() - TakenBackFor;
        var mine = await session.Query<StandingApprovalRule>()
            .Where(r => r.Owner == caller.Id && r.CircleId == caller.CircleId)
            .ToListAsync(ct);
        var active = mine.Where(r => r.Active).OrderByDescending(r => r.CreatedAt).ToList();
        var takenBack = mine.Where(r => r is { RevokedAt: { } at, RevokedBy: { } by } && by != caller.Id && at >= since)
            .OrderByDescending(r => r.RevokedAt).ToList();

        // A room is named only while the caller is in it: one they have left reads "A room", whatever it is called now.
        var roomIds = StandingApprovalView.RoomsOf(mine);
        var rooms = roomIds.Length == 0 ? new Dictionary<Guid, string>()
            : (await session.LoadManyAsync<Room>(ct, roomIds)).Where(r => r.People.Contains(caller.Id)).ToDictionary(r => r.Id, r => r.Name);
        var byIds = takenBack.Select(r => r.RevokedBy!.Value).Distinct().ToArray();
        var names = byIds.Length == 0 ? new Dictionary<Guid, string>()
            : (await session.LoadManyAsync<Person>(ct, byIds)).ToDictionary(p => p.Id, p => p.DisplayName);

        StandingApprovalView View(StandingApprovalRule r, bool withRevoke) => new(r.Id, r.Tool, r.Label,
            StandingApprovalView.WhereOf(r.Target, rooms, "Your own things"), r.CreatedAt,
            withRevoke ? names.GetValueOrDefault(r.RevokedBy!.Value, "Someone") : null, withRevoke ? r.RevokedAt : null);
        return new MyStandingApprovals([.. active.Select(r => View(r, false))], [.. takenBack.Select(r => View(r, true))]);
    }
}
