using Marten;
using Meshstead.Agents;
using Meshstead.Boards;
using Meshstead.Channels;
using Meshstead.Core.SystemMail;
using Meshstead.Devices;
using Meshstead.Mcp;
using Meshstead.Orgs;
using Meshstead.Providers;
using Meshstead.Search;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Admin;

public sealed record OnboardingChecklistView(
    bool Dismissed,
    bool HasProvider,
    bool HasAgent,
    bool HasNonDefaultOrgName,
    bool HasInvitedSomeone,
    bool HasSystemEmail,
    bool HasChannel = false,
    bool HasSearch = false,
    bool HasMcpServer = false,
    bool HasPairedDevice = false,
    bool HasBoard = false,
    bool HasReviewedWorkspaceNetwork = false);

public static class GetOnboardingEndpoint
{
    private static readonly string[] DefaultOrgNames = ["Meshstead", "Home", "My Workspace", "My Organization"];

    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/onboarding")]
    public static async Task<OnboardingChecklistView> Get(
        [NotBody] Person caller,
        IQuerySession session,
        ProviderDirectory directory,
        CancellationToken ct)
    {
        var batch = session.CreateBatchQuery();
        var orgTask = batch.Load<Organization>(caller.OrgId);
        var agentCountTask = batch.Query<AgentDefinition>().Where(a => a.OrgId == caller.OrgId).Count();
        var personCountTask = batch.Query<Person>().Where(p => p.OrgId == caller.OrgId).Count();
        var emailTask = batch.Load<SystemEmailSetting>(caller.OrgId);
        var channelTask = batch.Query<ChannelConfig>().Where(c => c.OrgId == caller.OrgId && c.Enabled).Any();
        var searchTask = batch.Load<SearchSetting>(caller.OrgId);
        var mcpTask = batch.Query<McpServer>().Where(m => m.OrgId == caller.OrgId && m.Enabled).Any();
        var deviceTask = UserDeviceStore.AnyActiveInOrg(batch, caller.OrgId);
        var boardTask = batch.Query<WorkBoard>().Where(b => b.OrgId == caller.OrgId && !b.Archived).Any();
        var networkAuditTask = batch.Query<OrgAudit>()
            .Where(a => a.OrgId == caller.OrgId
                && (a.Kind == OrgAuditKind.WorkspaceNetworkOn
                    || a.Kind == OrgAuditKind.WorkspaceNetworkOff
                    || a.Kind == OrgAuditKind.WorkspaceNetworkAllowlist))
            .Any();
        await batch.Execute(ct);

        var org = await orgTask;
        var providers = await directory.ListAsync(ct);

        var dismissed = org?.OnboardingDismissedAt is not null;
        var hasProvider = providers.Count > 0;
        var hasAgent = await agentCountTask > 0;
        var hasNonDefaultOrgName = org is not null
            && !string.IsNullOrWhiteSpace(org.Name)
            && !DefaultOrgNames.Contains(org.Name.Trim(), StringComparer.OrdinalIgnoreCase);
        var hasInvitedSomeone = await personCountTask > 1;
        var hasSystemEmail = await emailTask is { Enabled: true };
        var hasChannel = await channelTask;
        var hasSearch = await searchTask is not null;
        var hasMcpServer = await mcpTask;
        var hasPairedDevice = await deviceTask;
        var hasBoard = await boardTask;
        var hasReviewedWorkspaceNetwork =
            (org is not null && (org.WorkspaceNetworkOff || org.WorkspaceNetworkRestricted))
            || await networkAuditTask;

        return new OnboardingChecklistView(
            dismissed,
            hasProvider,
            hasAgent,
            hasNonDefaultOrgName,
            hasInvitedSomeone,
            hasSystemEmail,
            hasChannel,
            hasSearch,
            hasMcpServer,
            hasPairedDevice,
            hasBoard,
            hasReviewedWorkspaceNetwork);
    }
}

public static class DismissOnboardingEndpoint
{
    public static Task<Organization?> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.LoadAsync<Organization>(caller.OrgId, ct);

    public static ProblemDetails Validate([NotBody] Organization? org) =>
        org is null ? Refusals.NotFound() : WolverineContinue.NoProblems;

    [Authorize(Policy = Policies.Admin)]
    [WolverinePost("/api/admin/onboarding/dismiss"), EmptyResponse]
    public static IStorageAction<Organization> Post([NotBody] Organization org, TimeProvider clock)
    {
        if (org.OnboardingDismissedAt is not null)
            return Storage.Nothing<Organization>();

        org.OnboardingDismissedAt = clock.GetUtcNow();
        return Storage.Update(org);
    }
}
