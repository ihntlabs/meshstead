using Marten;
using Meshstead.MailCalendar;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Chat;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.MailCalendar;

/// <summary>
/// Secret-free wire view of an inline <see cref="MailCalConfigRequest"/> card delivered to the target person
/// in their private 1:1 thread. Never carries any password, app password, or token.
/// </summary>
public sealed record MailCalConfigRequestView(
    Guid Id,
    Guid ThreadId,
    Guid TurnId,
    string Agent,
    Guid TargetPersonId,
    string Target,
    string Title,
    string? Description,
    string PresetId,
    bool IsPinnedPreset,
    string DefaultLabel,
    string? SuggestedAddress,
    string? ImapEndpoint,
    bool ImapUseTls,
    string? SmtpEndpoint,
    bool SmtpUseTls,
    string? CalDavUrl,
    string? EndpointHost,
    bool OfferCalDav,
    string DefaultAccessMode,
    string Status,
    string? OutcomeSummary,
    bool CanSubmit,
    bool CanCancel,
    DateTimeOffset CreatedAt,
    DateTimeOffset? SubmittedAt,
    DateTimeOffset? CancelledAt)
{
    public static MailCalConfigRequestView Of(MailCalConfigRequest r, bool canSubmit, bool canCancel)
    {
        var primaryEndpoint = r.Target == MailCalConfigTarget.CalDav
            ? r.CalDavUrl
            : r.ImapEndpoint ?? r.CalDavUrl;
        var hostDisplay = string.IsNullOrWhiteSpace(primaryEndpoint)
            ? null
            : MailCalPresets.ExtractHostDisplay(primaryEndpoint);

        return new MailCalConfigRequestView(
            r.Id,
            r.ThreadId,
            r.TurnId,
            r.Agent,
            r.TargetPersonId,
            MailCalConfigRequestRules.ToWireTarget(r.Target),
            r.Title,
            r.Description,
            r.PresetId,
            r.IsPinnedPreset,
            r.DefaultLabel,
            r.SuggestedAddress,
            r.ImapEndpoint,
            r.ImapUseTls,
            r.SmtpEndpoint,
            r.SmtpUseTls,
            r.CalDavUrl,
            hostDisplay,
            r.OfferCalDav,
            MailCalRules.FormatAccessMode(r.DefaultAccessMode),
            MailCalConfigRequestRules.ToWireStatus(r.Status),
            r.OutcomeSummary,
            canSubmit,
            canCancel,
            r.CreatedAt,
            r.SubmittedAt,
            r.CancelledAt);
    }
}

public sealed record MailCalConfigActionScene(
    MailCalConfigRequest Request,
    ConversationThread Thread,
    Room Room,
    bool CanSubmit,
    bool CanCancel,
    bool Archived);

internal static class MailCalConfigRequestLoading
{
    public static async Task<(ProblemDetails, MailCalConfigActionScene?)> LoadActionAsync(
        Guid threadId,
        Guid requestId,
        Person caller,
        IQuerySession session,
        MailCalConfigRequestStore configStore,
        IOrgSnapshotSource snapshots,
        CancellationToken ct)
    {
        var found = await session.MemberThreadAsync(threadId, caller, ct);
        if (found is not { } pair)
            return (Refusals.NotFound(), null);

        var request = await configStore.FindByIdAsync(session, requestId, ct);
        if (request is null || request.ThreadId != threadId)
            return (Refusals.NotFound(), null);

        if (pair.Room.Kind != RoomKind.Private)
            return (Refusals.Forbidden(), null);

        var org = await snapshots.GetAsync(new OrgId(pair.Room.OrgId), ct);
        var viewer = new PersonId(caller.Id);
        var roomId = new RoomId(pair.Room.Id);
        if (!ApprovalAuthority.CanSeeMailCalConfigRequest(viewer, request, roomId, org))
            return (Refusals.Forbidden(), null);

        var (canSubmit, canCancel) = ApprovalAuthority.ForMailCalConfigRequestRole(viewer, request, roomId, org);
        return (WolverineContinue.NoProblems, new MailCalConfigActionScene(
            request,
            pair.Thread,
            pair.Room,
            canSubmit,
            canCancel,
            pair.Room.Archived));
    }
}
