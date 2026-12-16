using Marten;
using Meshstead.Addressing;
using Meshstead.Connections;
using Meshstead.MailCalendar;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Providers;
using Meshstead.Tools;
using Meshstead.Web.Chat;
using Meshstead.Web.Connections;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.MailCalendar;

/// <summary>
/// Body of <c>POST /api/threads/{threadId}/mail-cal-config-requests/{requestId}/submit</c>.
/// Secrets are never logged or printed: <see cref="ToString"/> omits <see cref="Password"/>.
/// </summary>
public sealed record SubmitMailCalConfigRequest(
    string? Label = null,
    string? AccountAddress = null,
    string? Username = null,
    string? Password = null,
    string? ImapEndpoint = null,
    bool? ImapUseTls = null,
    string? SmtpEndpoint = null,
    bool? SmtpUseTls = null,
    string? CalDavUrl = null,
    bool ConnectCalDav = false,
    string? MailAccessMode = null,
    bool AllowInSharedRoomsWithApproval = false)
{
    public override string ToString() =>
        $"{nameof(SubmitMailCalConfigRequest)} {{ Label = {Label}, AccountAddress = {AccountAddress}, ConnectCalDav = {ConnectCalDav}, MailAccessMode = {MailAccessMode} }}";
}

public sealed record MailCalConfigSubmitPlan(
    MailCalConfigActionScene Scene,
    string OutcomeSummary,
    string ConfirmationText,
    IReadOnlyList<MailCalAccountStore.PreparedUpsert> Upserts,
    IReadOnlyList<InternalDestination> NewDestinations,
    IReadOnlyList<DestinationAudit> DestinationAudits);

public static class SubmitMailCalConfigRequestEndpoint
{
    public const string PresetEndpointOverrideMessage = "Custom endpoints are not allowed for a pinned hosted preset.";

    public static async Task<(ProblemDetails, MailCalConfigSubmitPlan?)> LoadAsync(
        Guid threadId,
        Guid requestId,
        SubmitMailCalConfigRequest? body,
        [NotBody] Person caller,
        IQuerySession session,
        MailCalConfigRequestStore configStore,
        MailCalAccountStore accountStore,
        SecretKey secretKey,
        InternalDestinations destinations,
        IHostResolver resolver,
        GuardFloor floor,
        MailCalProviderFactory providerFactory,
        IOrgSnapshotSource snapshots,
        TimeProvider clock,
        CancellationToken ct)
    {
        var (loadProblem, scene) = await MailCalConfigRequestLoading.LoadActionAsync(
            threadId, requestId, caller, session, configStore, snapshots, ct);
        if (scene is null)
            return (loadProblem, null);

        if (!scene.CanSubmit)
            return (Refusals.Forbidden(), null);
        var orgDoc = await session.LoadAsync<Organization>(caller.OrgId, ct);
        if (orgDoc is not null && !orgDoc.IsPluginEnabled(MailCalendarPlugin.PluginId))
            return (Refusals.NotFound(), null);
        if (scene.Archived)
            return (Refusals.Conflict(RoomAccess.ArchivedTitle), null);
        if (scene.Request.Status != MailCalConfigRequestStatus.Pending)
            return (Refusals.Conflict(CancelMailCalConfigRequestEndpoint.AlreadyResolvedTitle), null);
        if (!secretKey.Present)
            return (new ProblemDetails { Status = StatusCodes.Status503ServiceUnavailable, Title = GitConnectionProblems.NoKey }, null);

        body ??= new SubmitMailCalConfigRequest();
        var req = scene.Request;
        var now = clock.GetUtcNow();
        var org = new OrgId(caller.OrgId);
        var owner = new PersonId(caller.Id);
        var callerIsAdmin = caller.Role == OrgRole.Admin;

        var accountAddress = body.AccountAddress?.Trim();
        if (string.IsNullOrWhiteSpace(accountAddress) || accountAddress.Length > MailCalConfigRequestRules.MaxAddressLength || accountAddress.IndexOfAny(['\r', '\n']) >= 0)
            return (Refusals.BadRequest("Enter a valid account email address or username."), null);

        if (string.IsNullOrWhiteSpace(body.Password))
            return (Refusals.BadRequest("Enter your password or app password."), null);

        var rawLabel = string.IsNullOrWhiteSpace(body.Label) ? req.DefaultLabel : body.Label;
        if (!MailCalRules.TryNormalizeLabel(rawLabel, out var normalizedLabel, out var labelErr))
            return (Refusals.BadRequest(labelErr!), null);

        var mailAccessMode = req.DefaultAccessMode;
        if (!string.IsNullOrWhiteSpace(body.MailAccessMode) && !MailCalRules.TryParseAccessMode(body.MailAccessMode, out mailAccessMode))
            return (Refusals.BadRequest("Mail access mode must be 'full', 'draft_only', or 'read_only'."), null);

        var username = string.IsNullOrWhiteSpace(body.Username) ? accountAddress : body.Username.Trim();
        var payload = new MailCalSecretPayload(Username: username, Password: body.Password);

        var approved = new List<ApprovedDestination>();
        var newDestinations = new List<InternalDestination>();
        var destinationAudits = new List<DestinationAudit>();
        var upserts = new List<MailCalAccountStore.PreparedUpsert>();

        string? canonicalImap = null;
        var imapUseTls = req.ImapUseTls;
        string? canonicalSmtp = null;
        var smtpUseTls = req.SmtpUseTls;
        string? canonicalCalDav = null;
        var connectCalDav = req.Target == MailCalConfigTarget.CalDav || (req.OfferCalDav && body.ConnectCalDav);

        if (req.IsPinnedPreset)
        {
            if (!MailCalPresets.TryGetPreset(req.PresetId, out var preset))
                return (Refusals.BadRequest("Unknown mail/calendar preset."), null);

            if (!MailCalPresets.MatchesImapEndpoint(preset, body.ImapEndpoint, body.ImapUseTls)
                || !MailCalPresets.MatchesSmtpEndpoint(preset, body.SmtpEndpoint, body.SmtpUseTls)
                || !MailCalPresets.MatchesCalDavUrl(preset, body.CalDavUrl))
            {
                return (Refusals.BadRequest(PresetEndpointOverrideMessage), null);
            }

            if (req.Target is MailCalConfigTarget.Fastmail or MailCalConfigTarget.ImapSmtp)
            {
                canonicalImap = preset.ImapEndpoint;
                imapUseTls = preset.ImapUseTls;
                canonicalSmtp = preset.SmtpEndpoint;
                smtpUseTls = preset.SmtpUseTls;
            }
            if (connectCalDav)
            {
                canonicalCalDav = Origin.TryParse(preset.CalDavUrl, out var calOrigin)
                    ? calOrigin.ToString()
                    : preset.CalDavUrl;
            }
        }
        else
        {
            if (req.Target == MailCalConfigTarget.ImapSmtp)
            {
                imapUseTls = body.ImapUseTls ?? req.ImapUseTls;
                smtpUseTls = body.SmtpUseTls ?? req.SmtpUseTls;

                var rawImap = string.IsNullOrWhiteSpace(body.ImapEndpoint) ? req.ImapEndpoint : body.ImapEndpoint;
                var imapCheck = await MailCalEndpointGuard.ValidateCustomHostPortAsync(
                    rawImap, imapUseTls ? 993 : 143, org, callerIsAdmin, destinations, resolver, floor, ct);
                if (!imapCheck.Allowed)
                    return (ProblemForEndpointCheck(imapCheck), null);

                canonicalImap = imapCheck.Canonical!;
                CollectApproved(imapCheck, caller, now, approved, newDestinations, destinationAudits);

                var rawSmtp = string.IsNullOrWhiteSpace(body.SmtpEndpoint) ? req.SmtpEndpoint : body.SmtpEndpoint;
                if (!string.IsNullOrWhiteSpace(rawSmtp))
                {
                    var smtpCheck = await MailCalEndpointGuard.ValidateCustomHostPortAsync(
                        rawSmtp, smtpUseTls ? 465 : 587, org, callerIsAdmin, destinations, resolver, floor, ct);
                    if (!smtpCheck.Allowed)
                        return (ProblemForEndpointCheck(smtpCheck), null);

                    canonicalSmtp = smtpCheck.Canonical!;
                    CollectApproved(smtpCheck, caller, now, approved, newDestinations, destinationAudits);
                }
            }
            else if (req.Target == MailCalConfigTarget.CalDav)
            {
                var rawCalDav = string.IsNullOrWhiteSpace(body.CalDavUrl) ? req.CalDavUrl : body.CalDavUrl;
                var calCheck = await MailCalEndpointGuard.ValidateCustomCalDavUrlAsync(
                    rawCalDav, org, callerIsAdmin, destinations, resolver, floor, ct);
                if (!calCheck.Allowed)
                    return (ProblemForEndpointCheck(calCheck), null);

                canonicalCalDav = calCheck.Canonical!;
                CollectApproved(calCheck, caller, now, approved, newDestinations, destinationAudits);
            }
            else
            {
                return (Refusals.BadRequest("Unsupported mail/calendar configuration target."), null);
            }
        }

        // Verify IMAP/SMTP live BEFORE storing anything.
        if (canonicalImap is not null)
        {
            var earlierMail = await accountStore.FindByScopeAndLabelAsync(
                org, MailCalAccountScope.Personal, owner, agentId: null, normalizedLabel, ct);
            var preparedMail = accountStore.PrepareUpsert(
                org,
                owner,
                normalizedLabel,
                MailCalAccountKind.Imap,
                accountAddress,
                canonicalImap,
                imapUseTls,
                canonicalSmtp,
                smtpUseTls,
                defaultCalendarId: null,
                payload,
                earlierMail,
                now,
                MailCalAccountScope.Personal,
                agentId: null,
                allowInSharedRoomsWithApproval: body.AllowInSharedRoomsWithApproval,
                mailAccessMode: mailAccessMode);

            var mailVerifyError = await VerifyMailLiveAsync(providerFactory, preparedMail.Account, payload, approved, body.Password, ct);
            if (mailVerifyError is not null)
                return (Refusals.BadRequest(mailVerifyError), null);

            upserts.Add(preparedMail);
        }

        // Verify CalDAV live BEFORE storing anything.
        string? calLabelUsed = null;
        if (connectCalDav && canonicalCalDav is not null)
        {
            calLabelUsed = canonicalImap is not null
                ? MailCalConfigRequestRules.CompanionCalendarLabel(normalizedLabel)
                : normalizedLabel;

            var earlierCal = await accountStore.FindByScopeAndLabelAsync(
                org, MailCalAccountScope.Personal, owner, agentId: null, calLabelUsed, ct);
            var preparedCal = accountStore.PrepareUpsert(
                org,
                owner,
                calLabelUsed,
                MailCalAccountKind.CalDav,
                accountAddress,
                canonicalCalDav,
                useTls: true,
                smtpEndpoint: null,
                smtpUseTls: true,
                defaultCalendarId: null,
                payload,
                earlierCal,
                now,
                MailCalAccountScope.Personal,
                agentId: null,
                allowInSharedRoomsWithApproval: body.AllowInSharedRoomsWithApproval,
                mailAccessMode: MailAccessMode.Full);

            var calVerifyError = await VerifyCalendarLiveAsync(providerFactory, preparedCal.Account, payload, approved, body.Password, ct);
            if (calVerifyError is not null)
                return (Refusals.BadRequest(calVerifyError), null);

            upserts.Add(preparedCal);
        }

        var (outcomeSummary, confirmationText) = BuildSecretFreeSummaries(
            req, accountAddress, normalizedLabel, calLabelUsed, canonicalImap, canonicalSmtp, canonicalCalDav, mailAccessMode);

        return (WolverineContinue.NoProblems, new MailCalConfigSubmitPlan(
            scene,
            outcomeSummary,
            confirmationText,
            upserts,
            newDestinations,
            destinationAudits));
    }

    [WolverinePost("/api/threads/{threadId}/mail-cal-config-requests/{requestId}/submit"), EmptyResponse]
    public static async Task<OutgoingMessages> Post(
        Guid threadId,
        Guid requestId,
        SubmitMailCalConfigRequest? body,
        [NotBody] Person caller,
        [NotBody] MailCalConfigSubmitPlan plan,
        IDocumentSession session,
        TimeProvider clock,
        EngagementSettings engagement,
        CancellationToken ct)
    {
        var req = plan.Scene.Request;
        var now = clock.GetUtcNow();

        foreach (var upsert in plan.Upserts)
            upsert.Execute(session);

        foreach (var dest in plan.NewDestinations)
            session.Insert(dest);

        foreach (var audit in plan.DestinationAudits)
            session.Insert(audit);

        req.Status = MailCalConfigRequestStatus.Submitted;
        req.SubmittedAt = now;
        req.DecidedBy = caller.Id;
        req.OutcomeSummary = plan.OutcomeSummary;
        MailCalConfigRequestStore.StageUpdate(session, req);

        var (messageId, postCascade, _) = await ThreadPosting.PostAsync(
            session, plan.Scene.Room, req.ThreadId, caller, plan.ConfirmationText, clock, engagement, ct);

        var cascade = new OutgoingMessages();
        if (messageId is not null)
            cascade.AddRange(postCascade);

        cascade.Add(new MailCalConfigRequestUpdated(req.Id, req.ThreadId));
        return cascade;
    }

    private static ProblemDetails ProblemForEndpointCheck(MailCalEndpointCheck check)
    {
        if (check.RequiresAdminForInternal)
        {
            return new ProblemDetails
            {
                Status = StatusCodes.Status403Forbidden,
                Title = PutServiceConnectionEndpoint.AdminRequiredForLocalNetwork,
            };
        }
        return Refusals.BadRequest(check.Error ?? "Could not validate the mail/calendar server endpoint.");
    }

    private static void CollectApproved(
        MailCalEndpointCheck check,
        Person caller,
        DateTimeOffset now,
        List<ApprovedDestination> approved,
        List<InternalDestination> newDestinations,
        List<DestinationAudit> audits)
    {
        if (check.ExistingApproved is { } existing)
        {
            approved.Add(existing);
            return;
        }
        if (check.InternalReach is { } internalReach && check.Host is not null)
        {
            if (newDestinations.Any(d => d.Port == check.Port && string.Equals(d.Host, check.Host, StringComparison.OrdinalIgnoreCase)))
                return;

            var dest = InternalDestination.Of(caller.OrgId, check.Host, check.Port, internalReach, caller.Id, now);
            var audit = DestinationAudit.Of(caller.OrgId, DestinationAuditKind.Allowed, caller.Id, dest.Host, dest.Port, now);
            newDestinations.Add(dest);
            audits.Add(audit);
            approved.Add(ApprovedDestination.Of(dest));
        }
    }

    private static async Task<string?> VerifyMailLiveAsync(
        MailCalProviderFactory factory,
        MailCalAccount account,
        MailCalSecretPayload payload,
        IReadOnlyList<ApprovedDestination> approved,
        string secretToScrub,
        CancellationToken ct)
    {
        try
        {
            using var providerSession = factory.CreateSession(account, payload, approved);
            var result = await providerSession.Mail!.VerifyAsync(ct);
            if (result.Ok) return null;
            return ScrubError(result.Error, secretToScrub, "Could not verify IMAP/SMTP credentials.");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return ScrubError(ex.Message, secretToScrub, "Could not verify IMAP/SMTP credentials.");
        }
    }

    private static async Task<string?> VerifyCalendarLiveAsync(
        MailCalProviderFactory factory,
        MailCalAccount account,
        MailCalSecretPayload payload,
        IReadOnlyList<ApprovedDestination> approved,
        string secretToScrub,
        CancellationToken ct)
    {
        try
        {
            using var providerSession = factory.CreateSession(account, payload, approved);
            var result = await providerSession.Calendar!.VerifyAsync(ct);
            if (result.Ok) return null;
            return ScrubError(result.Error, secretToScrub, "Could not verify CalDAV credentials.");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return ScrubError(ex.Message, secretToScrub, "Could not verify CalDAV credentials.");
        }
    }

    private static string ScrubError(string? raw, string secret, string fallback)
    {
        var message = string.IsNullOrWhiteSpace(raw) ? fallback : raw;
        return ProviderErrors.Scrub(message, secret);
    }

    private static (string OutcomeSummary, string ConfirmationText) BuildSecretFreeSummaries(
        MailCalConfigRequest req,
        string accountAddress,
        string primaryLabel,
        string? calLabel,
        string? imapEndpoint,
        string? smtpEndpoint,
        string? calDavUrl,
        MailAccessMode accessMode)
    {
        var modeText = MailCalRules.FormatAccessMode(accessMode);

        if (req.Target == MailCalConfigTarget.Fastmail && calLabel is not null)
        {
            var summary = $"Connected Fastmail mail ({primaryLabel}) and CalDAV calendar ({calLabel}) for {accountAddress}.";
            var confirm = $"Connected Fastmail mail ({imapEndpoint}, {smtpEndpoint}, access: {modeText}) and CalDAV calendar ({calDavUrl}) for {accountAddress}.";
            return (summary, confirm);
        }

        if (imapEndpoint is not null)
        {
            var providerName = MailCalPresets.TryGetPreset(req.PresetId, out var preset) ? preset.DisplayName : "IMAP/SMTP";
            var endpoints = smtpEndpoint is not null ? $"{imapEndpoint}, {smtpEndpoint}" : imapEndpoint;
            var summary = $"Connected {providerName} mail ({primaryLabel}) for {accountAddress}.";
            var confirm = $"Connected {providerName} mail ({endpoints}, access: {modeText}) for {accountAddress}.";
            return (summary, confirm);
        }

        var calProvider = MailCalPresets.TryGetPreset(req.PresetId, out var calPreset) ? calPreset.DisplayName : "CalDAV";
        var calSummary = $"Connected {calProvider} calendar ({primaryLabel}) for {accountAddress}.";
        var calConfirm = $"Connected {calProvider} calendar ({calDavUrl}) for {accountAddress}.";
        return (calSummary, calConfirm);
    }
}
