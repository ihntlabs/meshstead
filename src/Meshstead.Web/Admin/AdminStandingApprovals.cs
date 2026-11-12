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
/// A standing rule as an admin sees it. <see cref="Id"/> is the rule's handle (<see cref="StandingApprovalRule.Handle"/>),
/// never its id: the id is a hash of owner, tool, target and key, so an admin who may not see the key could confirm a guess
/// at it. The handle is what <c>DELETE /api/admin/standing-approvals/{handle}</c> takes. Always: whose it is, its tool and the kind of thing it is for
/// (<see cref="TargetKind"/>: <c>"person"</c>, <c>"room"</c> or <c>"circle"</c>), so any rule can be taken back. Its
/// <see cref="Key"/>, <see cref="Label"/> and the name in <see cref="Where"/> only when the admin may see the rule's target
/// themselves (<see cref="VisibilityPolicy.CanSee"/>): a key or label can name a host someone fetches from, or a list in a
/// room the admin is not in. Otherwise they are null and <see cref="Where"/> says only what kind of place it is. Never what
/// any call said: a label is fixed words from the tool, and the rule keeps no arguments.
/// </summary>
public sealed record AdminStandingApprovalView(Guid Id, Guid Owner, string OwnerName, string Tool, string TargetKind, string? Key, string? Label,
    string Where, DateTimeOffset CreatedAt);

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

        var circle = await new MartenCircleSnapshotSource(session).GetAsync(new CircleId(caller.CircleId), ct);
        var me = new PersonId(caller.Id);
        return rules.Select(r =>
        {
            var owner = names.GetValueOrDefault(r.Owner, "Someone");
            var kind = ApprovalView.TargetKind(r.Target);
            var sees = Scope.TryParse(r.Target, out var target) && VisibilityPolicy.CanSee(me, Visibility.Of(target), circle);
            return sees
                ? new AdminStandingApprovalView(r.Handle, r.Owner, owner, r.Tool, kind, r.Key, r.Label,
                    StandingApprovalView.WhereOf(r.Target, rooms, $"{owner}'s own things"), r.CreatedAt)
                : new AdminStandingApprovalView(r.Handle, r.Owner, owner, r.Tool, kind, null, null, HiddenWhere(kind), r.CreatedAt);
        }).ToList();
    }

    /// <summary>Where a rule applies, for an admin who may not see that place: only what kind of place it is.</summary>
    private static string HiddenWhere(string kind) => kind switch
    {
        "person" => "a rule for someone else's private space",
        "room" => "a rule in a room you're not in",
        _ => "a rule for a place you can't see",
    };
}
