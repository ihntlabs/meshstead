using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Turns;

namespace Meshstead.Web.Chat;

/// <summary>
/// An approval card as one person sees it. <see cref="Target"/> is what the call acts on: <c>"person"</c>,
/// <c>"room"</c> or <c>"org"</c> (<c>"unknown"</c> for one that cannot be placed). <see cref="CanApprove"/> and
/// <see cref="CanDeny"/> are what the caller may do, from <see cref="ApprovalAuthority.For"/>. <see cref="TurnKey"/>,
/// <see cref="StandingKey"/> and <see cref="StandingLabel"/> are what the card could be widened to (null: not offered), and
/// <see cref="TurnLabel"/> the words for what the turn would cover (null: the card does not offer the turn);
/// <see cref="CanAllowTurn"/> is whether the caller may allow it for the turn (<see cref="ApprovalAuthority.MayAllowForTurn"/>),
/// and <see cref="CanAlwaysAllow"/> whether they may always allow it (<see cref="ApprovalAuthority.MayAlwaysAllow"/>).
/// <see cref="Listening"/> is whether the turn that asked is a listening one (an untagged message to an engaged agent), so the
/// card can offer Send away; read from the turn's mode when the card is shown, not stored.
/// </summary>
public sealed record ApprovalView(Guid TurnId, string CallId, string Agent, string Tool, string Arguments, string Reason,
    Guid Owner, string OwnerName, string Target, bool CanApprove, bool CanDeny, DateTimeOffset RequestedAt, DateTimeOffset ExpiresAt,
    string? TurnKey, string? StandingKey, string? StandingLabel, bool CanAllowTurn, bool CanAlwaysAllow, string? TurnLabel, bool Listening,
    bool YoloEligible = false)
{
    /// <summary>
    /// The card for <paramref name="viewer"/>, or null when they may not see it (<see cref="ApprovalAuthority.CanSeeCard"/>).
    /// </summary>
    public static ApprovalView? For(PersonId viewer, PendingApproval a, RoomId threadRoom, OrgSnapshot org, string ownerName, bool listening)
    {
        if (!ApprovalAuthority.CanSeeCard(viewer, a, threadRoom, org)) return null;
        var isAcp = string.Equals(a.Target, AcpApprovals.Target, StringComparison.Ordinal);
        var (approve, deny) = isAcp
            ? (viewer.Value == a.Owner, viewer.Value == a.Owner)
            : ApprovalAuthority.For(viewer, a, threadRoom, org);
        var canAllowTurn = isAcp
            ? a.TurnKey is not null && viewer.Value == a.Owner && approve
            : ApprovalAuthority.MayAllowForTurn(viewer, a, threadRoom, org);
        var yoloEligible = !listening && !isAcp && ApprovalAuthority.MayYolo(viewer, a, threadRoom, org);
        return new ApprovalView(a.TurnId, a.CallId, a.Agent, a.Tool, a.ArgumentsJson, a.Reason, a.Owner, ownerName,
            isAcp ? "person" : TargetKind(a.Target), approve, deny, a.RequestedAt, a.ExpiresAt, a.TurnKey, a.StandingKey, a.StandingLabel,
            canAllowTurn, ApprovalAuthority.MayAlwaysAllow(viewer, a, threadRoom, org),
            a.TurnLabel, listening, yoloEligible);
    }

    /// <summary>The kind of thing a target scope names, as the card shows it.</summary>
    public static string TargetKind(string target) =>
        !Scope.TryParse(target, out var scope) ? "unknown"
        : scope.Kind switch
        {
            ScopeKind.Person => "person",
            ScopeKind.Room => "room",
            ScopeKind.Org => "org",
            _ => "unknown",
        };
}
