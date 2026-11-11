using Meshstead.Circles;
using Meshstead.Rooms;

namespace Meshstead.Web.Chat;

/// <summary>
/// An approval card as one person sees it. <see cref="Target"/> is what the call acts on: <c>"person"</c>,
/// <c>"room"</c> or <c>"circle"</c> (<c>"unknown"</c> for one that cannot be placed). <see cref="CanApprove"/> and
/// <see cref="CanDeny"/> are what the caller may do, from <see cref="ApprovalAuthority.For"/>.
/// </summary>
public sealed record ApprovalView(Guid TurnId, string CallId, string Agent, string Tool, string Arguments, string Reason,
    Guid Owner, string OwnerName, string Target, bool CanApprove, bool CanDeny, DateTimeOffset RequestedAt, DateTimeOffset ExpiresAt)
{
    /// <summary>
    /// The card for <paramref name="viewer"/>, or null when they may not see it (<see cref="ApprovalAuthority.CanSeeCard"/>).
    /// </summary>
    public static ApprovalView? For(PersonId viewer, PendingApproval a, RoomId threadRoom, CircleSnapshot circle, string ownerName)
    {
        if (!ApprovalAuthority.CanSeeCard(viewer, a, threadRoom, circle)) return null;
        var (approve, deny) = ApprovalAuthority.For(viewer, a, threadRoom, circle);
        return new ApprovalView(a.TurnId, a.CallId, a.Agent, a.Tool, a.ArgumentsJson, a.Reason, a.Owner, ownerName,
            TargetKind(a.Target), approve, deny, a.RequestedAt, a.ExpiresAt);
    }

    /// <summary>The kind of thing a target scope names, as the card shows it.</summary>
    public static string TargetKind(string target) =>
        !Scope.TryParse(target, out var scope) ? "unknown"
        : scope.Kind switch
        {
            ScopeKind.Person => "person",
            ScopeKind.Room => "room",
            ScopeKind.Circle => "circle",
            _ => "unknown",
        };
}
