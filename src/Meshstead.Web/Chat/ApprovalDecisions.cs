using System.Security.Claims;
using Marten;
using Microsoft.Extensions.Logging;
using Meshstead.Turns;
using Meshstead.Web.Auth;

namespace Meshstead.Web.Chat;

/// <summary>
/// A person's grant or denial of an approval card, shared by the two endpoints. Authority is decided only by
/// <see cref="Meshstead.Rooms.ApprovalAuthority"/>, under the thread lock, against the org as it is now
/// (<see cref="Approvals.DecideAsync"/>). 404: not in the room, no such pending approval, or a card the caller may
/// not see. 403: they see it but may not do this. 409: it has lapsed, or (for a grant) its owner has left the room.
/// An owner who has left declines the approval there and then, "owner-left", whichever button was pressed.
/// A grant for the turn or always (<paramref name="mode"/>), from someone who may approve the card (403 otherwise, whatever
/// the mode): 400 (<see cref="Approvals.CantWiden"/>) when the card offers no turn key, or no standing key; 403 unless the
/// caller is its asker (<see cref="Meshstead.Rooms.ApprovalAuthority.MayAllowForTurn"/>,
/// <see cref="Meshstead.Rooms.ApprovalAuthority.MayAlwaysAllow"/>). "Always" also makes the standing rule, in the same write.
/// </summary>
internal static class ApprovalDecisions
{
    public static async Task<IResult> DecideAsync(bool grant, Guid threadId, Guid turnId, string callId, ClaimsPrincipal user,
        IQuerySession session, IDocumentStore store, TurnWriter writer, ITurnNotifier notifier, TurnSettings settings,
        TimeProvider clock, ILogger logger, CancellationToken ct, ApprovalMode mode = ApprovalMode.Once)
    {
        var caller = await session.LoadCallerAsync(user, ct);
        if (await session.MemberThreadAsync(threadId, caller, ct) is null) return Results.NotFound();
        var me = new PersonId(caller.Id);

        var outcome = await Approvals.DecideAsync(writer, settings, clock, threadId, turnId, callId, async scene =>
        {
            var approval = scene.Approval;
            var room = new RoomId(scene.Thread.RoomId);
            if (!Meshstead.Rooms.ApprovalAuthority.CanSeeCard(me, approval, room, scene.Org))
                return new ApprovalVerdict(ApprovalAnswer.NotFound);
            var (approve, deny) = Meshstead.Rooms.ApprovalAuthority.For(me, approval, room, scene.Org);
            if (!(grant ? approve : deny)) return new ApprovalVerdict(ApprovalAnswer.Forbidden);
            // Widening: offered by the card, and only to its own asker. Asked only of someone who may approve the card at all,
            // so nobody else learns from the answer what the card offers.
            if (grant && ((mode == ApprovalMode.Turn && approval.TurnKey is null) || (mode == ApprovalMode.Always && approval.StandingKey is null)))
                return new ApprovalVerdict(ApprovalAnswer.CannotWiden);
            if (grant && mode == ApprovalMode.Turn && !Meshstead.Rooms.ApprovalAuthority.MayAllowForTurn(me, approval, room, scene.Org))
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

        await Approvals.AnnounceAsync(outcome, store, notifier, logger);
        return outcome.Answer switch
        {
            ApprovalAnswer.Decided when outcome.Decision is not null => Results.NoContent(),
            ApprovalAnswer.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
            ApprovalAnswer.CannotWiden => Results.Problem(statusCode: 400, title: Approvals.CantWiden),
            ApprovalAnswer.Expired or ApprovalAnswer.OwnerLeft or ApprovalAnswer.CannotRun => Results.Conflict(),
            _ => Results.NotFound(),
        };
    }
}
