using Marten;
using Meshstead.Agents;
using Meshstead.Connections;
using Meshstead.Jobs;
using Meshstead.MailCalendar;
using Meshstead.Orgs;
using Meshstead.Tools;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;
using Wolverine.Marten;
using Wolverine.Persistence;

namespace Meshstead.Web.MailCalendar;

public sealed record AdminMailCalAccountInput(
    string Scope,
    string Kind,
    string AccountAddress,
    string? AgentId = null,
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
    string? MailAccessMode = null)
{
    public override string ToString() => nameof(AdminMailCalAccountInput);
}

public sealed record AdminMailCalNotifyAccepted(Guid AccountId) : AcceptResponse("/api/admin/mail-calendar");

[Authorize(Policy = Policies.Admin)]
public static class ListAdminMailCalAccountsEndpoint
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

    [WolverineGet("/api/admin/mail-calendar")]
    public static IReadOnlyList<MailCalAccountView> Get([NotBody] IReadOnlyList<MailCalAccountView> views) => views;
}

[Authorize(Policy = Policies.Admin)]
public static class PutAdminMailCalAccountEndpoint
{
    public static async Task<(ProblemDetails, PutMailCalPlan?)> LoadAsync(
        string label,
        AdminMailCalAccountInput? input,
        [NotBody] Person caller,
        IQuerySession session,
        MailCalAccountStore store,
        SecretKey key,
        InternalDestinations destinations,
        IHostResolver resolver,
        GuardFloor floor,
        MailCalProviderFactory factory,
        TimeProvider clock,
        CancellationToken ct)
    {
        if (input is null)
            return (Refusals.BadRequest("Account settings are required."), null);

        if (!MailCalRules.TryParseScope(input.Scope, out var scope) || scope == MailCalAccountScope.Personal)
            return (Refusals.BadRequest("Admin-managed account scope must be 'org' or 'agent'."), null);

        string? resolvedAgentId = null;
        if (scope == MailCalAccountScope.Agent)
        {
            if (string.IsNullOrWhiteSpace(input.AgentId))
                return (Refusals.BadRequest("Select an agent for an agent-scoped mailbox."), null);
            var candidateId = input.AgentId.Trim().ToLowerInvariant();
            var agent = await session.LoadAsync<AgentDefinition>(candidateId, ct);
            if (agent is null || agent.OrgId != caller.OrgId || agent.Runtime != AgentRuntimeKind.Native || agent.OwnerPersonId is not null)
                return (Refusals.BadRequest("That agent was not found in your organization."), null);
            resolvedAgentId = agent.Id;
        }

        var sharedInput = new MailCalAccountInput(
            input.Kind,
            input.AccountAddress,
            input.Endpoint,
            input.UseTls,
            input.Username,
            input.Password,
            input.BearerToken,
            input.RefreshToken,
            input.ClientId,
            input.ClientSecret,
            input.SmtpEndpoint,
            input.SmtpUseTls,
            input.DefaultCalendarId,
            AllowInSharedRoomsWithApproval: false,
            MailAccessMode: input.MailAccessMode);

        return await MailCalPutHelper.PrepareAsync(
            label,
            sharedInput,
            scope,
            resolvedAgentId,
            allowInSharedRoomsWithApproval: false,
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
    }

    [WolverinePut("/api/admin/mail-calendar/{label}")]
    public static (MailCalAccountView, IMartenOp, IStorageAction<InternalDestination>, IStorageAction<DestinationAudit>) Put(
        AdminMailCalAccountInput input,
        [NotBody] PutMailCalPlan plan) =>
        (
            MailCalAccountView.Of(plan.Upsert.Account, plan.HasSiblingGoogleAddress),
            plan.Upsert.ToOp(),
            plan.NewDestination is not null ? Storage.Insert(plan.NewDestination) : Storage.Nothing<InternalDestination>(),
            plan.DestinationAudit is not null ? Storage.Insert(plan.DestinationAudit) : Storage.Nothing<DestinationAudit>()
        );
}

[Authorize(Policy = Policies.Admin)]
public static class DeleteAdminMailCalAccountEndpoint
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
        var account = await store.FindSharedAsync(new OrgId(caller.OrgId), id, ct);
        if (account is null)
            return (Refusals.NotFound(), null);

        var revocation = await revocations.PrepareForMailCalAsync(account, store, catalog, clock.GetUtcNow(), ct);
        return (WolverineContinue.NoProblems, new DeleteMailCalAccountPlan(account, revocation));
    }

    [WolverineDelete("/api/admin/mail-calendar/{id}"), EmptyResponse]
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

[Authorize(Policy = Policies.Admin)]
public static class CheckAdminMailCalAccountEndpoint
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
        var account = await store.FindSharedAsync(new OrgId(caller.OrgId), id, ct);
        if (account is null) return (Refusals.NotFound(), null, null);
        var secret = await store.OpenSecretAsync(account, ct);
        if (secret is null) return (Refusals.BadRequest("Credentials could not be opened."), null, null);
        return (WolverineContinue.NoProblems, account, secret);
    }

    [WolverinePost("/api/admin/mail-calendar/{id}/check")]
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

[Authorize(Policy = Policies.Admin)]
public static class NotifyAdminMailCalAccountEndpoint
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
        var account = await store.FindSharedAsync(new OrgId(caller.OrgId), id, ct);
        return account is null ? (Refusals.NotFound(), null) : (WolverineContinue.NoProblems, account);
    }

    [WolverinePost("/api/admin/mail-calendar/{id}/notify")]
    public static (AdminMailCalNotifyAccepted, OutgoingMessages) Post(
        [NotBody] MailCalAccount account,
        TimeProvider clock) =>
        (
            new AdminMailCalNotifyAccepted(account.Id),
            [new MailCalAccountActivity(account.OrgId, account.Owner, account.Id, clock.GetUtcNow(), SharedAccount: true)]
        );
}

[Authorize(Policy = Policies.Admin)]
public static class SetAdminMailCalAccessModeEndpoint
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
        var account = await store.FindSharedAsync(new OrgId(caller.OrgId), id, ct);
        if (account is null) return (Refusals.NotFound(), null);
        if (!account.SupportsMail)
            return (Refusals.BadRequest("Calendar-only accounts do not have a mail access mode."), null);
        if (input is null || !MailCalRules.TryParseAccessMode(input.MailAccessMode, out _))
            return (Refusals.BadRequest("Mail access mode must be 'full', 'draft_only', or 'read_only'."), null);
        var hasSibling = await MailCalAccountView.HasSiblingGoogleAddressAsync(account, store, ct);
        return (WolverineContinue.NoProblems, new LoadedMailCalAccount(account, hasSibling));
    }

    [WolverinePut("/api/admin/mail-calendar/{id}/access-mode")]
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
