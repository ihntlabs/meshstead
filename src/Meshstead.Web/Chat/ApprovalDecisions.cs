using Marten;
using Microsoft.Extensions.Logging;
using Meshstead.Orgs;
using Meshstead.Turns;

namespace Meshstead.Web.Chat;

/// <summary>
/// A person's grant or denial of an approval card, shared by the two endpoints. The endpoints' own <c>LoadAsync</c> has already
/// let the caller in (the member gate: a 404 problem for someone not in the room). Authority is decided only by
/// <see cref="Meshstead.Rooms.ApprovalAuthority"/>, under the thread lock, against the org as it is now
/// (<see cref="Approvals.DecideAsync"/>). 404: no such pending approval, or a card the caller may
/// not see. 403: they see it but may not do this. 409: it has lapsed, or (for a grant) its owner has left the room.
/// An owner who has left declines the approval there and then, "owner-left", whichever button was pressed.
/// A grant for the turn or always (<paramref name="mode"/>), from someone who may approve the card (403 otherwise, whatever
/// the mode): 400 (<see cref="Approvals.CantWiden"/>) when the card offers no turn key, or no standing key; 403 unless the
/// caller is its asker (<see cref="Meshstead.Rooms.ApprovalAuthority.MayAllowForTurn"/>,
/// <see cref="Meshstead.Rooms.ApprovalAuthority.MayAlwaysAllow"/>). "Always" also makes the standing rule, in the same write.
/// The 403 and 404 carry the fixed RFC problem body, the same bytes as the gate's.
/// </summary>
internal static class ApprovalDecisions
{
    // Idiom deviation: the verdict is decided inside the write (TurnWriter, under the thread lock, against the org as it is then), so
    // it cannot be a Validate/Load ProblemDetails, and from the endpoint method a ProblemDetails would answer 200 (skill
    // wolverine-http-return-types, "Traps"). Default 2 of plan 2026-11-16-idiom-cleanup-2: keep IResult, with the shared refusal bytes
    // for the 403/404 (Refusals through TypedResults.Problem, byte-identical to a Load's problem). The rest of this helper (the
    // TurnWriter write, the announce after it, the logger from a factory) is audit A H5, a Tier 3 design item, and is unchanged.
    public static async Task<IResult> DecideAsync(bool grant, Guid threadId, Guid turnId, string callId, Person caller,
        IDocumentStore store, TurnWriter writer, ITurnNotifier notifier, TurnSettings settings,
        TimeProvider clock, ILogger logger, CancellationToken ct, ApprovalMode mode = ApprovalMode.Once,
        IAcpPermissionCoordinator? acpCoordinator = null)
    {
        var me = new PersonId(caller.Id);

        var outcome = await Approvals.DecideAsync(writer, settings, clock, threadId, turnId, callId, async scene =>
        {
            var approval = scene.Approval;
            var room = new RoomId(scene.Thread.RoomId);
            if (!Meshstead.Rooms.ApprovalAuthority.CanSeeCard(me, approval, room, scene.Org))
                return new ApprovalVerdict(ApprovalAnswer.NotFound);
            var isAcp = string.Equals(approval.Target, AcpApprovals.Target, StringComparison.Ordinal);
            var (approve, deny) = isAcp
                ? (me.Value == approval.Owner, me.Value == approval.Owner)
                : Meshstead.Rooms.ApprovalAuthority.For(me, approval, room, scene.Org);
            if (!(grant ? approve : deny)) return new ApprovalVerdict(ApprovalAnswer.Forbidden);
            // Widening: offered by the card, and only to its own asker. Asked only of someone who may approve the card at all,
            // so nobody else learns from the answer what the card offers.
            if (grant && ((mode == ApprovalMode.Turn && approval.TurnKey is null) || (mode == ApprovalMode.Always && approval.StandingKey is null)))
                return new ApprovalVerdict(ApprovalAnswer.CannotWiden);
            var mayAllowForTurn = isAcp
                ? approval.TurnKey is not null && me.Value == approval.Owner && approve
                : Meshstead.Rooms.ApprovalAuthority.MayAllowForTurn(me, approval, room, scene.Org);
            if (grant && mode == ApprovalMode.Turn && !mayAllowForTurn)
                return new ApprovalVerdict(ApprovalAnswer.Forbidden);
            if (grant && mode == ApprovalMode.Always && !Meshstead.Rooms.ApprovalAuthority.MayAlwaysAllow(me, approval, room, scene.Org))
                return new ApprovalVerdict(ApprovalAnswer.Forbidden);
            // An archived room is quiet: nothing is granted in it, even by a card the archive's own cleanup has not reached yet. A grant
            // and a deny alike end the call as declined for the room.
            if (scene.Room is { Archived: true })
                return new ApprovalVerdict(ApprovalAnswer.Decided,
                    ApprovalDecision.Decline(null, Approvals.RoomArchivedReason, Approvals.RoomArchived));
            if (approval.ExpiresAt <= scene.Now) return new ApprovalVerdict(ApprovalAnswer.Expired);

            // The owner has gone: nothing is granted, and nobody acts for someone who is no longer here. A grant is
            // answered 409 (it did not happen); a deny is done (the call will not run), recorded as the owner leaving.
            if (!scene.OwnerInRoom)
                return new ApprovalVerdict(grant ? ApprovalAnswer.OwnerLeft : ApprovalAnswer.Decided, ApprovalDecision.Decline(null,
                    Approvals.OwnerLeftReason, Approvals.OwnerLeft(await scene.NameOfAsync(approval.Owner))));
            return new ApprovalVerdict(ApprovalAnswer.Decided, grant
                ? ApprovalDecision.Grant(caller.Id, mode)
                : ApprovalDecision.Decline(caller.Id, "denied", Approvals.Declined(caller.DisplayName)));
        }, ct);

        if (acpCoordinator is not null
            && outcome.Answer == ApprovalAnswer.Decided
            && outcome.Decision is { } acpDecision
            && string.Equals(outcome.Approval?.Target, AcpApprovals.Target, StringComparison.Ordinal))
        {
            var modeStr = !acpDecision.Granted
                ? "deny"
                : acpDecision.Mode == ApprovalMode.Turn
                    ? "turn"
                    : "once";
            await acpCoordinator.NotifyServerDecisionAsync(turnId, callId, acpDecision.Granted, modeStr, ct);
        }

        await Approvals.AnnounceAsync(outcome, store, notifier, logger);
        return outcome.Answer switch
        {
            ApprovalAnswer.Decided when outcome.Decision is not null => Results.NoContent(),
            ApprovalAnswer.Forbidden => TypedResults.Problem(Refusals.Forbidden()),
            ApprovalAnswer.CannotWiden => Results.Problem(statusCode: 400, title: Approvals.CantWiden),
            ApprovalAnswer.Expired or ApprovalAnswer.OwnerLeft or ApprovalAnswer.CannotRun => Results.Conflict(),
            _ => TypedResults.Problem(Refusals.NotFound()),
        };
    }
}
