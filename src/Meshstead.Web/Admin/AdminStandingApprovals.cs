using System.Security.Claims;
using Marten;
using Microsoft.AspNetCore.Authorization;
using Meshstead.Circles;
using Meshstead.Rooms;
using Meshstead.Web.Auth;
using Meshstead.Web.Chat;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

/// <summary>
/// A standing rule as an admin sees it: whose it is, its key, its label and where it applies. Never what any call said: a
/// label is fixed words from the tool, and the rule keeps no arguments.
/// </summary>
public sealed record AdminStandingApprovalView(Guid Id, Guid Owner, string OwnerName, string Tool, string Key, string Label, string Where,
    DateTimeOffset CreatedAt);

public static class AdminStandingApprovalsEndpoint
{
    /// <summary>Every active standing rule in the circle, newest first, with its owner's name.</summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/standing-approvals")]
    public static async Task<IReadOnlyList<AdminStandingApprovalView>> Get(ClaimsPrincipal user, IQuerySession session, CancellationToken ct)
    {
        var caller = await session.LoadCallerAsync(user, ct);
        var rules = (await session.Query<StandingApprovalRule>().Where(r => r.CircleId == caller.CircleId).ToListAsync(ct))
            .Where(r => r.Active).OrderByDescending(r => r.CreatedAt).ToList();

        var roomIds = StandingApprovalView.RoomsOf(rules);
        var rooms = roomIds.Length == 0 ? new Dictionary<Guid, string>()
            : (await session.LoadManyAsync<Room>(ct, roomIds)).ToDictionary(r => r.Id, r => r.Name);
        var ownerIds = rules.Select(r => r.Owner).Distinct().ToArray();
        var names = ownerIds.Length == 0 ? new Dictionary<Guid, string>()
            : (await session.LoadManyAsync<Person>(ct, ownerIds)).ToDictionary(p => p.Id, p => p.DisplayName);

        return rules.Select(r =>
        {
            var owner = names.GetValueOrDefault(r.Owner, "Someone");
            return new AdminStandingApprovalView(r.Id, r.Owner, owner, r.Tool, r.Key, r.Label,
                StandingApprovalView.WhereOf(r.Target, rooms, $"{owner}'s own things"), r.CreatedAt);
        }).ToList();
    }
}
