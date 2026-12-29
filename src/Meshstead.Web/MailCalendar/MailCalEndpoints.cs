using System.Net;
using System.Net.Sockets;
using Marten;
using Meshstead.Connections;
using Meshstead.Jobs;
using Meshstead.MailCalendar;
using Meshstead.MailCalendar.Providers;
using Meshstead.Orgs;
using Meshstead.Tools;
using Meshstead.Web.Connections;
using Meshstead.Web.Jobs;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;
using Wolverine.Marten;
using Wolverine.Persistence;

namespace Meshstead.Web.MailCalendar;

public sealed record MailCalAccountView(
    Guid Id,
    string Label,
    string Scope,
    string? AgentId,
    bool AllowInSharedRoomsWithApproval,
    string Kind,
    string AccountAddress,
    string Endpoint,
    bool UseTls,
    string? SmtpEndpoint,
    bool SmtpUseTls,
    string? DefaultCalendarId,
    bool SupportsMail,
    bool SupportsCalendar,
    string MailAccessMode,
    DateTimeOffset ConnectedAt,
    DateTimeOffset UpdatedAt,
    bool SupportsUpstreamRevocation = false,
    string? ConnectedAppsUrl = null)
{
    public static MailCalAccountView Of(MailCalAccount a, bool hasSiblingGoogleAddress = false)
    {
        var isGoogle = a.Kind == MailCalAccountKind.Google;
        return new(
            a.Id,
            a.Label,
            a.Scope.ToString().ToLowerInvariant(),
            a.AgentId,
            a.AllowInSharedRoomsWithApproval,
            a.Kind.ToString().ToLowerInvariant(),
            a.AccountAddress,
            a.Endpoint,
            a.UseTls,
            a.SmtpEndpoint,
            a.SmtpUseTls,
            a.DefaultCalendarId,
            a.SupportsMail,
            a.SupportsCalendar,
            MailCalRules.FormatAccessMode(a.SupportsMail ? a.MailAccessMode : Meshstead.MailCalendar.MailAccessMode.Full),
            a.ConnectedAt,
            a.UpdatedAt,
            SupportsUpstreamRevocation: isGoogle && !hasSiblingGoogleAddress && !string.IsNullOrWhiteSpace(GoogleMailCalOAuth.Descriptor.RevocationEndpoint),
            ConnectedAppsUrl: isGoogle ? GoogleMailCalOAuth.Descriptor.ConnectedAppsUrl : null);
    }

    internal static async Task<IReadOnlyList<MailCalAccountView>> ListOfAsync(
        OrgId org,
        IReadOnlyList<MailCalAccount> accounts,
        MailCalAccountStore store,
        CancellationToken ct)
    {
        if (accounts.Count == 0) return [];
        Dictionary<string, int>? googleCounts = accounts.Any(a => a.Kind == MailCalAccountKind.Google)
            ? await store.ListGoogleAddressCountsAsync(org, ct)
            : null;
        return [.. accounts.Select(a => Of(
            a,
            hasSiblingGoogleAddress: googleCounts is not null
                && a.Kind == MailCalAccountKind.Google
                && !string.IsNullOrWhiteSpace(a.AccountAddress)
                && googleCounts.TryGetValue(a.AccountAddress.Trim(), out var count)
                && count > 1))];
    }

    internal static async Task<bool> HasSiblingGoogleAddressAsync(
        MailCalAccount account,
        MailCalAccountStore store,
        CancellationToken ct)
    {
        if (account.Kind != MailCalAccountKind.Google || string.IsNullOrWhiteSpace(account.AccountAddress))
            return false;
        var others = await store.ListGoogleAddressesAsync(new OrgId(account.OrgId), [account.Id], ct);
        return others.Contains(account.AccountAddress.Trim());
    }
}

public sealed record MailCalAccountInput(
    string Kind,
    string AccountAddress,
    string? Endpoint = null,
    bool UseTls = true,
    string? Username = null,
    string? Password = null,
    string? BearerToken = null,
    string? RefreshToken = null,
    string? ClientId = null,
    string? ClientSecret = null,
    string? SmtpEndpoint = null,
    bool SmtpUseTls = true,
    string? DefaultCalendarId = null,
    bool AllowInSharedRoomsWithApproval = false,
    string? MailAccessMode = null)
{
    public override string ToString() => nameof(MailCalAccountInput);
}

public sealed record SetSharedRoomApprovalInput(bool AllowInSharedRoomsWithApproval);

public sealed record SetMailAccessModeInput(string MailAccessMode);

public sealed record MailCalCheckView(bool Ok, string? AccountDisplay, string? Error);

public sealed record MailCalNotifyAccepted(Guid AccountId) : AcceptResponse("/api/me/mail-calendar");

public sealed record PutMailCalPlan(
    MailCalAccountStore.PreparedUpsert Upsert,
    InternalDestination? NewDestination,
    DestinationAudit? DestinationAudit,
    bool HasSiblingGoogleAddress = false);

public sealed record LoadedMailCalAccount(MailCalAccount Account, bool HasSiblingGoogleAddress = false);

public static class ListMailCalAccountsEndpoint
{
    public static async Task<IReadOnlyList<MailCalAccountView>> LoadAsync(
        [NotBody] Person caller,
        IQuerySession session,
        MailCalAccountStore store,
        CancellationToken ct)
    {
        var org = await session.LoadAsync<Organization>(caller.OrgId, ct);
        if (org is not null && !org.IsPluginEnabled(MailCalendarPlugin.PluginId)) return [];
        var orgId = new OrgId(caller.OrgId);
        var accounts = await store.ListAsync(orgId, new PersonId(caller.Id), ct);
        return await MailCalAccountView.ListOfAsync(orgId, accounts, store, ct);
    }

    [WolverineGet("/api/me/mail-calendar")]
    public static IReadOnlyList<MailCalAccountView> Get([NotBody] IReadOnlyList<MailCalAccountView> views) => views;
}

public static class ListSharedMailCalAccountsEndpoint
{
    public static async Task<IReadOnlyList<MailCalAccountView>> LoadAsync(
        [NotBody] Person caller,
        IQuerySession session,
        MailCalAccountStore store,
        CancellationToken ct)
    {
        var org = await session.LoadAsync<Organization>(caller.OrgId, ct);
        if (org is not null && !org.IsPluginEnabled(MailCalendarPlugin.PluginId)) return [];
        var orgId = new OrgId(caller.OrgId);
        var accounts = await store.ListSharedInOrgAsync(orgId, ct);
        return await MailCalAccountView.ListOfAsync(orgId, accounts, store, ct);
    }

    [WolverineGet("/api/mail-calendar/shared")]
    public static IReadOnlyList<MailCalAccountView> Get([NotBody] IReadOnlyList<MailCalAccountView> views) => views;
}

public static class SetMailCalSharedRoomsEndpoint
{
    public static async Task<(ProblemDetails, LoadedMailCalAccount?)> LoadAsync(
        Guid id,
        [NotBody] Person caller,
        IQuerySession session,
        MailCalAccountStore store,
        CancellationToken ct)
    {
        var org = await session.LoadAsync<Organization>(caller.OrgId, ct);
        if (org is not null && !org.IsPluginEnabled(MailCalendarPlugin.PluginId))
            return (Refusals.NotFound(), null);
        var account = await store.FindAsync(new OrgId(caller.OrgId), new PersonId(caller.Id), id, ct);
        if (account is null) return (Refusals.NotFound(), null);
        var hasSibling = await MailCalAccountView.HasSiblingGoogleAddressAsync(account, store, ct);
        return (WolverineContinue.NoProblems, new LoadedMailCalAccount(account, hasSibling));
    }

    [WolverinePut("/api/me/mail-calendar/{id}/shared-rooms")]
    public static (MailCalAccountView, Update<MailCalAccount>) Put(
        SetSharedRoomApprovalInput input,
        [NotBody] LoadedMailCalAccount loaded,
        TimeProvider clock)
    {
        var account = loaded.Account;
        account.AllowInSharedRoomsWithApproval = input.AllowInSharedRoomsWithApproval;
        account.UpdatedAt = clock.GetUtcNow();
        return (MailCalAccountView.Of(account, loaded.HasSiblingGoogleAddress), Storage.Update(account));
    }
}

public static class SetMailCalAccessModeEndpoint
{
    public static async Task<(ProblemDetails, LoadedMailCalAccount?)> LoadAsync(
        Guid id,
        SetMailAccessModeInput? input,
        [NotBody] Person caller,
        IQuerySession session,
        MailCalAccountStore store,
        CancellationToken ct)
    {
        var org = await session.LoadAsync<Organization>(caller.OrgId, ct);
        if (org is not null && !org.IsPluginEnabled(MailCalendarPlugin.PluginId))
            return (Refusals.NotFound(), null);
        var account = await store.FindAsync(new OrgId(caller.OrgId), new PersonId(caller.Id), id, ct);
        if (account is null) return (Refusals.NotFound(), null);
        if (!account.SupportsMail)
            return (Refusals.BadRequest("Calendar-only accounts do not have a mail access mode."), null);
        if (input is null || !MailCalRules.TryParseAccessMode(input.MailAccessMode, out _))
            return (Refusals.BadRequest("Mail access mode must be 'full', 'draft_only', or 'read_only'."), null);
        var hasSibling = await MailCalAccountView.HasSiblingGoogleAddressAsync(account, store, ct);
        return (WolverineContinue.NoProblems, new LoadedMailCalAccount(account, hasSibling));
    }

    [WolverinePut("/api/me/mail-calendar/{id}/access-mode")]
    public static (MailCalAccountView, Update<MailCalAccount>) Put(
        SetMailAccessModeInput input,
        [NotBody] LoadedMailCalAccount loaded,
        TimeProvider clock)
    {
        var account = loaded.Account;
        MailCalRules.TryParseAccessMode(input.MailAccessMode, out var mode);
        account.MailAccessMode = mode;
        account.UpdatedAt = clock.GetUtcNow();
        return (MailCalAccountView.Of(account, loaded.HasSiblingGoogleAddress), Storage.Update(account));
    }
}

public static class PutMailCalAccountEndpoint
{
    public static Task<(ProblemDetails, PutMailCalPlan?)> LoadAsync(
        string label,
        MailCalAccountInput? input,
        [NotBody] Person caller,
        IQuerySession session,
        MailCalAccountStore store,
        SecretKey key,
        InternalDestinations destinations,
        IHostResolver resolver,
        GuardFloor floor,
        MailCalProviderFactory factory,
        TimeProvider clock,
        CancellationToken ct) =>
        MailCalPutHelper.PrepareAsync(
            label,
            input,
            MailCalAccountScope.Personal,
            agentId: null,
            input?.AllowInSharedRoomsWithApproval ?? false,
            caller,
            session,
            store,
            key,
            destinations,
            resolver,
            floor,
            factory,
            clock,
            ct);

    [WolverinePut("/api/me/mail-calendar/{label}")]
    public static (MailCalAccountView, IMartenOp, IStorageAction<InternalDestination>, IStorageAction<DestinationAudit>) Put(
        MailCalAccountInput input,
        [NotBody] PutMailCalPlan plan) =>
        (
            MailCalAccountView.Of(plan.Upsert.Account, plan.HasSiblingGoogleAddress),
            plan.Upsert.ToOp(),
            plan.NewDestination is not null ? Storage.Insert(plan.NewDestination) : Storage.Nothing<InternalDestination>(),
            plan.DestinationAudit is not null ? Storage.Insert(plan.DestinationAudit) : Storage.Nothing<DestinationAudit>()
        );
}

internal static class MailCalPutHelper
{
    public static async Task<(ProblemDetails, PutMailCalPlan?)> PrepareAsync(
        string label,
        MailCalAccountInput? input,
        MailCalAccountScope scope,
        string? agentId,
        bool allowInSharedRoomsWithApproval,
        Person caller,
        IQuerySession querySession,
        MailCalAccountStore store,
        SecretKey key,
        InternalDestinations destinations,
        IHostResolver resolver,
        GuardFloor floor,
        MailCalProviderFactory factory,
        TimeProvider clock,
        CancellationToken ct)
    {
        var orgDoc = await querySession.LoadAsync<Organization>(caller.OrgId, ct);
        if (orgDoc is not null && !orgDoc.IsPluginEnabled(MailCalendarPlugin.PluginId))
            return (Refusals.NotFound(), null);

        if (!key.Present)
            return (new ProblemDetails { Status = StatusCodes.Status503ServiceUnavailable, Title = GitConnectionProblems.NoKey }, null);

        if (!MailCalRules.TryNormalizeLabel(label, out var normalized, out var labelError))
            return (Refusals.BadRequest(labelError!), null);

        if (input is null || !Enum.TryParse<MailCalAccountKind>(input.Kind, ignoreCase: true, out var kind))
            return (Refusals.BadRequest("Kind must be one of: jmap, imap, caldav, google."), null);

        if (string.IsNullOrWhiteSpace(input.AccountAddress))
            return (Refusals.BadRequest("An account email address or username is required."), null);

        var payload = new MailCalSecretPayload(
            Username: string.IsNullOrWhiteSpace(input.Username) ? input.AccountAddress.Trim() : input.Username.Trim(),
            Password: string.IsNullOrWhiteSpace(input.Password) ? null : input.Password,
            BearerToken: string.IsNullOrWhiteSpace(input.BearerToken) ? null : input.BearerToken,
            RefreshToken: string.IsNullOrWhiteSpace(input.RefreshToken) ? null : input.RefreshToken,
            ClientId: string.IsNullOrWhiteSpace(input.ClientId) ? null : input.ClientId,
            ClientSecret: string.IsNullOrWhiteSpace(input.ClientSecret) ? null : input.ClientSecret);

        if (!payload.HasAnyCredential())
            return (Refusals.BadRequest("Provide a password, bearer token, or OAuth refresh token."), null);

        var org = new OrgId(caller.OrgId);
        var approved = new List<ApprovedDestination>();
        InternalDestination? newDest = null;
        DestinationAudit? audit = null;
        var now = clock.GetUtcNow();

        string canonicalEndpoint;
        string? canonicalSmtp = null;

        if (kind == MailCalAccountKind.Google)
        {
            canonicalEndpoint = "https://gmail.googleapis.com:443";
        }
        else if (kind == MailCalAccountKind.Imap)
        {
            var defaultPort = input.UseTls ? 993 : 143;
            if (!MailCalRules.TryParseHostPort(input.Endpoint, defaultPort, out var host, out var port, out var ep, out var epErr))
                return (Refusals.BadRequest(epErr!), null);
            canonicalEndpoint = ep;

            var reachProblem = await ClassifyAndPinHostAsync(host, port, isHttps: true, caller, org, destinations, resolver, floor, now, approved, d => newDest = d, a => audit = a, ct);
            if (reachProblem is not null) return (reachProblem, null);

            if (!string.IsNullOrWhiteSpace(input.SmtpEndpoint))
            {
                var smtpDefPort = input.SmtpUseTls ? 465 : 587;
                if (!MailCalRules.TryParseHostPort(input.SmtpEndpoint, smtpDefPort, out var sh, out var sp, out var sep, out var serr))
                    return (Refusals.BadRequest(serr!), null);
                canonicalSmtp = sep;
                var smtpReach = await ClassifyAndPinHostAsync(sh, sp, isHttps: true, caller, org, destinations, resolver, floor, now, approved, d => newDest ??= d, a => audit ??= a, ct);
                if (smtpReach is not null) return (smtpReach, null);
            }
        }
        else
        {
            if (!Origin.TryParse(input.Endpoint, out var origin))
                return (Refusals.BadRequest("Enter a valid http:// or https:// server origin (e.g. https://api.fastmail.com)."), null);
            canonicalEndpoint = origin.ToString();

            var reachProblem = await ClassifyAndPinHostAsync(origin.Host, origin.Port, origin.IsHttps, caller, org, destinations, resolver, floor, now, approved, d => newDest = d, a => audit = a, ct);
            if (reachProblem is not null) return (reachProblem, null);
        }

        var mailAccessMode = MailAccessMode.Full;
        if (!string.IsNullOrWhiteSpace(input.MailAccessMode) && !MailCalRules.TryParseAccessMode(input.MailAccessMode, out mailAccessMode))
            return (Refusals.BadRequest("Mail access mode must be 'full', 'draft_only', or 'read_only'."), null);

        var earlier = await store.FindByScopeAndLabelAsync(
            org,
            scope,
            scope == MailCalAccountScope.Personal ? new PersonId(caller.Id) : null,
            agentId,
            normalized,
            ct);
        var candidate = store.PrepareUpsert(
            org,
            new PersonId(caller.Id),
            label.Trim(),
            kind,
            input.AccountAddress,
            canonicalEndpoint,
            input.UseTls,
            canonicalSmtp,
            input.SmtpUseTls,
            input.DefaultCalendarId,
            payload,
            earlier,
            now,
            scope,
            agentId,
            allowInSharedRoomsWithApproval,
            mailAccessMode);

        using (var session = factory.CreateSession(candidate.Account, payload, approved))
        {
            var verify = session.Mail is not null
                ? await session.Mail.VerifyAsync(ct)
                : await session.Calendar!.VerifyAsync(ct);
            if (!verify.Ok)
                return (Refusals.BadRequest(verify.Error ?? "Could not verify the mail/calendar credentials."), null);
        }

        var hasSiblingGoogle = await MailCalAccountView.HasSiblingGoogleAddressAsync(candidate.Account, store, ct);
        return (WolverineContinue.NoProblems, new PutMailCalPlan(candidate, newDest, audit, hasSiblingGoogle));
    }

    private static async Task<ProblemDetails?> ClassifyAndPinHostAsync(
        string host,
        int port,
        bool isHttps,
        Person caller,
        OrgId org,
        InternalDestinations destinations,
        IHostResolver resolver,
        GuardFloor floor,
        DateTimeOffset now,
        List<ApprovedDestination> approved,
        Action<InternalDestination> setDest,
        Action<DestinationAudit> setAudit,
        CancellationToken ct)
    {
        if (await destinations.FindAsync(org, host, port, ct) is { Addresses.Count: > 0 } existing)
        {
            approved.Add(ApprovedDestination.Of(existing));
            return null;
        }

        IPAddress[] addresses;
        if (IPAddress.TryParse(host, out var literal))
        {
            addresses = [literal];
        }
        else
        {
            try { addresses = await resolver.ResolveAsync(host, ct); }
            catch (SocketException) { addresses = []; }
        }

        switch (Reach.Classify(isHttps, addresses, floor))
        {
            case ReachVerdict.Public:
                return null;
            case ReachVerdict.Refused refused:
                return Refusals.BadRequest(Reach.Says(refused.Why, host, port));
            case ReachVerdict.Internal internalReach:
                if (caller.Role != OrgRole.Admin)
                {
                    return new ProblemDetails
                    {
                        Status = StatusCodes.Status403Forbidden,
                        Title = PutServiceConnectionEndpoint.AdminRequiredForLocalNetwork,
                    };
                }
                var dest = InternalDestination.Of(caller.OrgId, host, port, internalReach, caller.Id, now);
                var audit = DestinationAudit.Of(caller.OrgId, DestinationAuditKind.Allowed, caller.Id, dest.Host, dest.Port, now);
                setDest(dest);
                setAudit(audit);
                approved.Add(ApprovedDestination.Of(dest));
                return null;
            default:
                return null;
        }
    }
}

public sealed record DeleteMailCalAccountPlan(MailCalAccount Account, PreparedOAuthRevocation? Revocation);

public static class DeleteMailCalAccountEndpoint
{
    public static async Task<(ProblemDetails, DeleteMailCalAccountPlan?)> LoadAsync(
        Guid id,
        [NotBody] Person caller,
        MailCalAccountStore store,
        OAuthRevocationStore revocations,
        IOAuthAppCatalog catalog,
        TimeProvider clock,
        CancellationToken ct)
    {
        var account = await store.FindAsync(new OrgId(caller.OrgId), new PersonId(caller.Id), id, ct);
        if (account is null)
            return (Refusals.NotFound(), null);

        var revocation = await revocations.PrepareForMailCalAsync(account, store, catalog, clock.GetUtcNow(), ct);
        return (WolverineContinue.NoProblems, new DeleteMailCalAccountPlan(account, revocation));
    }

    [WolverineDelete("/api/me/mail-calendar/{id}"), EmptyResponse]
    public static (IEnumerable<IMartenOp>, OutgoingMessages) Delete([NotBody] DeleteMailCalAccountPlan plan)
    {
        List<IMartenOp> ops = [MailCalAccountStore.DeleteOp(plan.Account)];
        var cascade = new OutgoingMessages();
        if (plan.Revocation is not null)
        {
            ops.Add(plan.Revocation.ToOp());
            cascade.Add(plan.Revocation.Message);
        }
        return (ops, cascade);
    }
}

public static class CheckMailCalAccountEndpoint
{
    public static async Task<(ProblemDetails, MailCalAccount?, MailCalSecretPayload?)> LoadAsync(
        Guid id,
        [NotBody] Person caller,
        IQuerySession session,
        MailCalAccountStore store,
        CancellationToken ct)
    {
        var org = await session.LoadAsync<Organization>(caller.OrgId, ct);
        if (org is not null && !org.IsPluginEnabled(MailCalendarPlugin.PluginId))
            return (Refusals.NotFound(), null, null);
        var account = await store.FindAsync(new OrgId(caller.OrgId), new PersonId(caller.Id), id, ct);
        if (account is null) return (Refusals.NotFound(), null, null);
        var secret = await store.OpenSecretAsync(account, ct);
        if (secret is null) return (Refusals.BadRequest("Credentials could not be opened."), null, null);
        return (WolverineContinue.NoProblems, account, secret);
    }

    [WolverinePost("/api/me/mail-calendar/{id}/check")]
    public static async Task<MailCalCheckView> PostAsync(
        [NotBody] MailCalAccount account,
        [NotBody] MailCalSecretPayload secret,
        MailCalProviderFactory factory,
        CancellationToken ct)
    {
        using var session = await factory.OpenAsync(account, secret, ct);
        var result = session.Mail is not null
            ? await session.Mail.VerifyAsync(ct)
            : await session.Calendar!.VerifyAsync(ct);
        return new MailCalCheckView(result.Ok, result.AccountDisplay, result.Error);
    }
}

public static class NotifyMailCalAccountEndpoint
{
    public static async Task<(ProblemDetails, MailCalAccount?)> LoadAsync(
        Guid id,
        [NotBody] Person caller,
        IQuerySession session,
        MailCalAccountStore store,
        CancellationToken ct)
    {
        var org = await session.LoadAsync<Organization>(caller.OrgId, ct);
        if (org is not null && !org.IsPluginEnabled(MailCalendarPlugin.PluginId))
            return (Refusals.NotFound(), null);
        var account = await store.FindAsync(new OrgId(caller.OrgId), new PersonId(caller.Id), id, ct);
        return account is null ? (Refusals.NotFound(), null) : (WolverineContinue.NoProblems, account);
    }

    [WolverinePost("/api/me/mail-calendar/{id}/notify")]
    public static (MailCalNotifyAccepted, OutgoingMessages) Post(
        [NotBody] MailCalAccount account,
        TimeProvider clock) =>
        (
            new MailCalNotifyAccepted(account.Id),
            [new MailCalAccountActivity(account.OrgId, account.Owner, account.Id, clock.GetUtcNow())]
        );
}
