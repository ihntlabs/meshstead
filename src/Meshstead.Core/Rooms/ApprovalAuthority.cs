using Meshstead.Orgs;

namespace Meshstead.Rooms;

/// <summary>
/// Who may see, approve and deny an approval card: the one place it is decided. Authority
/// follows what the action acts on (the card's <see cref="PendingApproval.Target"/>, found by the tool on the
/// server), plus roles. A person's own things: only that person approves; they or an admin may deny. A room's or
/// the org's things: the person who asked, or an admin who is in that room, may do either. Nobody acts on a
/// card they may not see. Every answer is judged against the org as it is now, and fails closed.
/// </summary>
public static class ApprovalAuthority
{
    private static readonly IReadOnlySet<PersonId> NoShares = new HashSet<PersonId>();

    /// <summary>
    /// Whether <paramref name="viewer"/> may see the card. All of: they are in the thread's room now; they were in
    /// the audience the card was made for; they may see what the turn had read (a room-scoped record carrying the
    /// card's source tags, so a tag rule added after the card was made hides it); and, if they are a guest today,
    /// the card was made while a guest was present, because a card made among members may quote what a guest
    /// must not see.
    /// </summary>
    public static bool CanSeeCard(PersonId viewer, PendingApproval approval, RoomId threadRoom, OrgSnapshot org)
    {
        if (!org.People.TryGetValue(viewer, out var role)) return false;
        if (!org.RoomMembers.TryGetValue(threadRoom, out var members) || !members.Contains(viewer)) return false;
        if (!approval.Audience.Contains(viewer.Value)) return false;

        var quoted = new Visibility(Scope.Room(threadRoom), approval.SourceTags.ToHashSet(StringComparer.Ordinal), NoShares, false);
        if (!VisibilityPolicy.CanSee(viewer, quoted, org)) return false;

        return role != OrgRole.Guest || approval.BuiltWithGuest;
    }

    /// <summary>
    /// What <paramref name="viewer"/> may do with the card. Someone who cannot see it may do nothing. A target that
    /// cannot be placed (unreadable, an agent's, another org's) is never approved by anyone; the owner or an
    /// admin may still deny it.
    /// </summary>
    public static (bool Approve, bool Deny) For(PersonId viewer, PendingApproval approval, RoomId threadRoom, OrgSnapshot org)
    {
        if (!CanSeeCard(viewer, approval, threadRoom, org)) return (false, false);

        var owner = viewer.Value == approval.Owner;
        var admin = org.People.TryGetValue(viewer, out var role) && role == OrgRole.Admin;

        if (!Scope.TryParse(approval.Target, out var target)) return (false, owner || admin);

        switch (target.Kind)
        {
            case ScopeKind.Person:
                // Only the person whose things they are approves, and only their own request.
                var theirs = target == Scope.Person(viewer);
                return (theirs && owner, theirs || admin);

            case ScopeKind.Room:
                var inTarget = Guid.TryParse(target.Id, out var roomId)
                    && org.RoomMembers.TryGetValue(new RoomId(roomId), out var members)
                    && members.Contains(viewer);
                var mayRoom = owner || (admin && inTarget);
                return (mayRoom, mayRoom);

            case ScopeKind.Org when target == Scope.Org(org.Id):
                // CanSeeCard has already placed the viewer in the thread's room.
                var mayOrg = owner || admin;
                return (mayOrg, mayOrg);

            default:
                return (false, owner || admin);
        }
    }

    /// <summary>
    /// Whether <paramref name="viewer"/> may widen the card to "allow for this turn": the card names a turn key, the viewer
    /// is the person who asked, and <see cref="For"/> says they may approve it. Someone approving another's request (an
    /// admin, "by X for Y") may approve it once, and only once. Asked again, against the org as it is then, each time an
    /// allowance is used.
    /// </summary>
    public static bool MayAllowForTurn(PersonId viewer, PendingApproval approval, RoomId threadRoom, OrgSnapshot org) =>
        approval.TurnKey is not null && viewer.Value == approval.Owner && For(viewer, approval, threadRoom, org).Approve;

    /// <summary>
    /// Whether <paramref name="viewer"/> may "always allow" the card, making a standing rule: the card names a standing key,
    /// the viewer is the person who asked, and <see cref="For"/> says they may approve it. Someone approving another's request
    /// is never offered it. Asked again, against the org as it is then, each time a rule is used.
    /// </summary>
    public static bool MayAlwaysAllow(PersonId viewer, PendingApproval approval, RoomId threadRoom, OrgSnapshot org) =>
        approval.StandingKey is not null && viewer.Value == approval.Owner && For(viewer, approval, threadRoom, org).Approve;

    /// <summary>
    /// Whether <paramref name="viewer"/> may let Meshstead reach a new address on the org's network (an internal destination): they
    /// are an admin of <paramref name="org"/>, as it is now. Asked each time, against the org as it is then, so a demoted admin may not.
    /// </summary>
    public static bool MayAllowDestination(PersonId viewer, OrgSnapshot org) =>
        org.People.TryGetValue(viewer, out var role) && role == OrgRole.Admin;
}
