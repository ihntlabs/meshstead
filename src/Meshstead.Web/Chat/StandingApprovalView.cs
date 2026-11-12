using Meshstead.Rooms;

namespace Meshstead.Web.Chat;

/// <summary>
/// One of a person's standing rules, as they see it: what it covers (<see cref="Label"/>, made by the tool from fixed words,
/// never from a call's arguments), and <see cref="Where"/> it applies. <see cref="RevokedByName"/> and <see cref="RevokedAt"/>
/// are set only on a rule someone else took back.
/// </summary>
public sealed record StandingApprovalView(Guid Id, string Tool, string Label, string Where, DateTimeOffset CreatedAt,
    string? RevokedByName, DateTimeOffset? RevokedAt)
{
    /// <summary>What a rule's target is called: <paramref name="own"/> for a person's things, else the room's name.</summary>
    public static string WhereOf(string target, IReadOnlyDictionary<Guid, string> roomNames, string own) =>
        !Scope.TryParse(target, out var scope) ? "Somewhere that can't be named"
        : scope.Kind switch
        {
            ScopeKind.Person => own,
            ScopeKind.Room when Guid.TryParse(scope.Id, out var room) => roomNames.GetValueOrDefault(room, "A room"),
            ScopeKind.Circle => "Everyone's things",
            _ => "Somewhere that can't be named",
        };

    /// <summary>The ids of the rooms <paramref name="rules"/> apply in, to name them.</summary>
    public static Guid[] RoomsOf(IEnumerable<StandingApprovalRule> rules) =>
        [.. rules.Select(r => Scope.TryParse(r.Target, out var s) && s.Kind == ScopeKind.Room && Guid.TryParse(s.Id, out var id) ? id : Guid.Empty)
            .Where(id => id != Guid.Empty).Distinct()];
}

/// <summary>
/// A person's standing rules: the active ones, newest first, and the ones someone else took back in the last
/// <see cref="ListStandingApprovalsEndpoint.TakenBackFor"/>, which is how they are told.
/// </summary>
public sealed record MyStandingApprovals(StandingApprovalView[] Active, StandingApprovalView[] TakenBack);
