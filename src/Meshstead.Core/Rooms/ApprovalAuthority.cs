using System.Collections.Frozen;
using Meshstead.Config;
using Meshstead.MailCalendar;
using Meshstead.Mcp;
using Meshstead.Orgs;
using Meshstead.Tools;
using Meshstead.Vault;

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
    /// <summary>
    /// Whether <paramref name="viewer"/> may see the card: they are in the thread's room now, and they were in the
    /// audience the card was made for.
    /// </summary>
    public static bool CanSeeCard(PersonId viewer, PendingApproval approval, RoomId threadRoom, OrgSnapshot org)
    {
        if (!org.RoomMembers.TryGetValue(threadRoom, out var members) || !members.Contains(viewer)) return false;
        return approval.Audience.Contains(viewer.Value);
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

    /// <summary>Danger rules that yolo mode never auto-approves, even in the holder's own workspace.</summary>
    public static readonly FrozenSet<string> YoloHardlineKeys =
        new HashSet<string>(StringComparer.Ordinal)
        {
            "danger:delete-all",
            "danger:fork-bomb",
            "danger:force-push",
            "danger:delete-remote",
            "danger:gh-delete-repo",
            "danger:gh-public",
        }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>True when <paramref name="key"/> (or any combined part of it) is on <see cref="YoloHardlineKeys"/>.</summary>
    public static bool IsYoloHardline(string key) =>
        ApprovalKeys.Parts(key).Any(YoloHardlineKeys.Contains);

    /// <summary>
    /// Explicit allowlist of routine, non-admin <see cref="ScopeKind.Org"/> turn keys permitted under active YOLO mode:
    /// knowledge collection/document writes (<c>knowledge-write:*</c>) and routine org-scoped calendar/mail-draft actions
    /// (<c>mailcal-org:*</c> or <c>&lt;32-hex-guid&gt;:calendar_create|calendar_update|mail_draft</c>).
    /// Org-admin, network, and MCP-registration mutations are never allowlisted here.
    /// </summary>
    public static bool IsYoloEligibleOrgKey(string key)
    {
        if (key.Length > "knowledge-write:".Length && key.StartsWith("knowledge-write:", StringComparison.Ordinal))
            return true;
        if (key.Length > "mailcal-org:".Length && key.StartsWith("mailcal-org:", StringComparison.Ordinal))
            return true;
        if (key.EndsWith(":calendar_create", StringComparison.Ordinal)
            || key.EndsWith(":calendar_update", StringComparison.Ordinal)
            || key.EndsWith(":mail_draft", StringComparison.Ordinal))
        {
            var colon = key.IndexOf(':');
            return colon == 32 && Guid.TryParseExact(key.AsSpan(0, colon), "N", out _);
        }
        return false;
    }

    /// <summary>
    /// Whether <paramref name="holder"/>'s active yolo mode may auto-approve <paramref name="approval"/>:
    /// the card names a non-hardline turn key (checked across every part of <see cref="ApprovalKeys.Parts"/>),
    /// the holder is its asker, the thread's room has not disabled member yolo, the target is either:
    /// (a) the holder's own <see cref="Scope.Person"/>,
    /// (b) a <see cref="Scope.Room"/> the holder belongs to (and that has not disabled member yolo), or
    /// (c) <see cref="Scope.Org"/> for an allowlisted routine content key (<see cref="IsYoloEligibleOrgKey"/>),
    /// and <see cref="For"/> says they may approve it against <paramref name="org"/> as it is now.
    /// </summary>
    public static bool MayYolo(PersonId holder, PendingApproval approval, RoomId threadRoom, OrgSnapshot org)
    {
        if (approval.TurnKey is not { Length: > 0 } key) return false;
        if (IsYoloHardline(key)) return false;
        if (holder.Value != approval.Owner) return false;
        if (org.YoloDisabledRooms?.Contains(threadRoom) == true) return false;
        if (!Scope.TryParse(approval.Target, out var target)) return false;

        var targetAllowed = target.Kind switch
        {
            ScopeKind.Person => target == Scope.Person(holder),
            ScopeKind.Room => Guid.TryParse(target.Id, out var roomGuid)
                && new RoomId(roomGuid) is var targetRoom
                && org.RoomMembers.TryGetValue(targetRoom, out var members)
                && members.Contains(holder)
                && org.YoloDisabledRooms?.Contains(targetRoom) != true,
            ScopeKind.Org => target == Scope.Org(org.Id) && IsYoloEligibleOrgKey(key),
            _ => false,
        };

        return targetAllowed && For(holder, approval, threadRoom, org).Approve;
    }

    /// <summary>
    /// Whether <paramref name="viewer"/> may see an inline vault request card: they are currently in
    /// <paramref name="threadRoom"/> of the request's org and were in the request's audience (or are its target person).
    /// </summary>
    public static bool CanSeeVaultRequest(PersonId viewer, VaultRequest request, RoomId threadRoom, OrgSnapshot org)
    {
        if (request.OrgId != org.Id.Value || request.RoomId != threadRoom.Value) return false;
        if (!org.RoomMembers.TryGetValue(threadRoom, out var members) || !members.Contains(viewer)) return false;
        return request.Audience.Count == 0
            ? viewer.Value == request.TargetPersonId
            : request.Audience.Contains(viewer.Value);
    }

    /// <summary>
    /// What <paramref name="viewer"/> may do with an inline vault request card: only the target person may submit
    /// credentials into their own vault (<see cref="ScopeKind.Person"/>); the target person or an org admin in the room may cancel.
    /// Resolved requests (<c>Pending</c> != status) always return <c>(false, false)</c>.
    /// </summary>
    public static (bool Submit, bool Cancel) ForVaultRequest(PersonId viewer, VaultRequest request, RoomId threadRoom, OrgSnapshot org)
    {
        if (request.Status != VaultRequestStatus.Pending) return (false, false);
        return ForVaultRequestRole(viewer, request, threadRoom, org);
    }

    /// <summary>Role-based submit/cancel authority ignoring current status, so action endpoints distinguish 403 from 409.</summary>
    public static (bool Submit, bool Cancel) ForVaultRequestRole(PersonId viewer, VaultRequest request, RoomId threadRoom, OrgSnapshot org)
    {
        if (!CanSeeVaultRequest(viewer, request, threadRoom, org)) return (false, false);
        var target = Scope.Person(new PersonId(request.TargetPersonId));
        var isTarget = target == Scope.Person(viewer);
        var isAdmin = org.People.TryGetValue(viewer, out var role) && role == OrgRole.Admin;
        return (isTarget, isTarget || isAdmin);
    }

    /// <summary>
    /// Whether <paramref name="viewer"/> may see an inline MCP elicitation card: they are currently in
    /// <paramref name="threadRoom"/> of the request's org and were in the request's audience (or are its target person).
    /// </summary>
    public static bool CanSeeElicitation(PersonId viewer, McpElicitationRequestInfo request, RoomId threadRoom, OrgSnapshot org)
    {
        if (request.OrgId != org.Id.Value || request.RoomId != threadRoom.Value) return false;
        if (!org.RoomMembers.TryGetValue(threadRoom, out var members) || !members.Contains(viewer)) return false;
        return request.Audience.Count == 0
            ? viewer.Value == request.TargetPersonId
            : request.Audience.Contains(viewer.Value);
    }

    /// <summary>
    /// What <paramref name="viewer"/> may do with an inline MCP elicitation card: only the target person may accept/submit;
    /// the target person or an org admin in the room may decline/cancel. Resolved requests always return <c>(false, false)</c>.
    /// </summary>
    public static (bool Accept, bool Decline) ForElicitation(PersonId viewer, McpElicitationRequestInfo request, RoomId threadRoom, OrgSnapshot org)
    {
        if (request.Status != McpElicitationStatus.Pending) return (false, false);
        return ForElicitationRole(viewer, request, threadRoom, org);
    }

    /// <summary>Role-based accept/decline authority ignoring current status, so action endpoints distinguish 403 from 409.</summary>
    public static (bool Accept, bool Decline) ForElicitationRole(PersonId viewer, McpElicitationRequestInfo request, RoomId threadRoom, OrgSnapshot org)
    {
        if (!CanSeeElicitation(viewer, request, threadRoom, org)) return (false, false);
        var isTarget = viewer.Value == request.TargetPersonId;
        var isAdmin = org.People.TryGetValue(viewer, out var role) && role == OrgRole.Admin;
        return (isTarget, isTarget || isAdmin);
    }

    /// <summary>
    /// Whether <paramref name="viewer"/> may see an inline admin configuration card:
    /// strictly private 1:1 room with only <paramref name="viewer"/>, <paramref name="viewer"/> is the target person
    /// and sole audience member, AND <paramref name="viewer"/> is currently an active <see cref="OrgRole.Admin"/> of the org.
    /// Demoted or disabled admins fail closed.
    /// </summary>
    public static bool CanSeeConfigRequest(PersonId viewer, AdminConfigRequest request, RoomId threadRoom, OrgSnapshot org)
    {
        if (request.OrgId != org.Id.Value || request.RoomId != threadRoom.Value) return false;
        if (viewer.Value != request.TargetPersonId) return false;
        if (!org.People.TryGetValue(viewer, out var role) || role != OrgRole.Admin) return false;
        if (!org.RoomMembers.TryGetValue(threadRoom, out var members) || members.Count != 1 || !members.Contains(viewer)) return false;
        return request.Audience.Count == 1 && request.Audience[0] == viewer.Value;
    }

    /// <summary>
    /// What <paramref name="viewer"/> may do with an inline admin configuration card: only the target active admin
    /// in their private 1:1 room may submit or cancel. Resolved requests always return <c>(false, false)</c>.
    /// </summary>
    public static (bool Submit, bool Cancel) ForConfigRequest(PersonId viewer, AdminConfigRequest request, RoomId threadRoom, OrgSnapshot org)
    {
        if (request.Status != AdminConfigRequestStatus.Pending) return (false, false);
        return ForConfigRequestRole(viewer, request, threadRoom, org);
    }

    /// <summary>Role-based submit/cancel authority ignoring current status, so action endpoints distinguish 403 from 409.</summary>
    public static (bool Submit, bool Cancel) ForConfigRequestRole(PersonId viewer, AdminConfigRequest request, RoomId threadRoom, OrgSnapshot org) =>
        CanSeeConfigRequest(viewer, request, threadRoom, org) ? (true, true) : (false, false);

    /// <summary>
    /// Whether <paramref name="viewer"/> may see an inline personal mail/calendar configuration card:
    /// strictly private 1:1 room with only <paramref name="viewer"/>, <paramref name="viewer"/> is an active member
    /// of the org, and <paramref name="viewer"/> is the sole target person and sole audience member.
    /// </summary>
    public static bool CanSeeMailCalConfigRequest(PersonId viewer, MailCalConfigRequest request, RoomId threadRoom, OrgSnapshot org)
    {
        if (request.OrgId != org.Id.Value || request.RoomId != threadRoom.Value) return false;
        if (viewer.Value != request.TargetPersonId) return false;
        if (!org.People.ContainsKey(viewer)) return false;
        if (!org.RoomMembers.TryGetValue(threadRoom, out var members) || members.Count != 1 || !members.Contains(viewer)) return false;
        return request.Audience.Count == 1 && request.Audience[0] == viewer.Value;
    }

    /// <summary>
    /// What <paramref name="viewer"/> may do with an inline personal mail/calendar configuration card: only the target
    /// person in their private 1:1 room may submit or cancel. Resolved requests always return <c>(false, false)</c>.
    /// </summary>
    public static (bool Submit, bool Cancel) ForMailCalConfigRequest(PersonId viewer, MailCalConfigRequest request, RoomId threadRoom, OrgSnapshot org)
    {
        if (request.Status != MailCalConfigRequestStatus.Pending) return (false, false);
        return ForMailCalConfigRequestRole(viewer, request, threadRoom, org);
    }

    /// <summary>Role-based submit/cancel authority ignoring current status, so action endpoints distinguish 403 from 409.</summary>
    public static (bool Submit, bool Cancel) ForMailCalConfigRequestRole(PersonId viewer, MailCalConfigRequest request, RoomId threadRoom, OrgSnapshot org) =>
        CanSeeMailCalConfigRequest(viewer, request, threadRoom, org) ? (true, true) : (false, false);
}
