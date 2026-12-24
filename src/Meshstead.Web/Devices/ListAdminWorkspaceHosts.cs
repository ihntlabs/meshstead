using Marten;
using Meshstead.Devices;
using Meshstead.NodeProtocol;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Wolverine.Attributes;
using Wolverine.Http;

namespace Meshstead.Web.Devices;

public sealed record WorkspaceHostScopeView(
    string RoomScope,
    IReadOnlyList<Guid> AllowedRoomIds,
    IReadOnlyList<Guid> AllowedBoardIds,
    bool AllowScheduledJobs,
    bool AllowSubagents)
{
    public static WorkspaceHostScopeView From(WorkspaceHostScope? scope)
    {
        var s = scope ?? new WorkspaceHostScope();
        return new WorkspaceHostScopeView(
            s.RoomScope.ToString(),
            s.AllowedRoomIds,
            s.AllowedBoardIds,
            s.AllowScheduledJobs,
            s.AllowSubagents);
    }
}

public sealed record AdminWorkspaceHostRootView(
    string Alias,
    string Path,
    bool GitRepo);

public sealed record AdminWorkspaceHostAcpAgentView(
    string Slug,
    string Preset,
    string DisplayName,
    bool Healthy,
    string? Error);

public sealed record AdminWorkspaceHostView(
    Guid Id,
    string Name,
    string Slug,
    string TokenPrefix,
    string? Os,
    string? Arch,
    string? ClientVersion,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastSeenAt,
    bool Online,
    bool InGraceWindow,
    bool Paused,
    DateTimeOffset? ConnectedAt,
    string WorkspacePosture,
    bool AllowGitWorktrees,
    WorkspaceHostScopeView Scope,
    IReadOnlyList<AdminWorkspaceHostRootView> WorkspaceRoots,
    IReadOnlyList<AdminWorkspaceHostAcpAgentView> AcpAgents,
    bool AllowGitClones = true,
    bool CloneOnly = false);

public sealed record AdminWorkspaceHostsResponse(
    bool AllowWorkspaceHosts,
    IReadOnlyList<AdminWorkspaceHostView> Hosts);

[NonTransactional]
public static class ListAdminWorkspaceHostsEndpoint
{
    [Authorize(Policy = Policies.Admin)]
    [NonTransactional]
    [WolverineGet("/api/admin/workspace-hosts")]
    public static async Task<AdminWorkspaceHostsResponse> Get(
        [NotBody] Person caller,
        IQuerySession session,
        NodeConnectionRegistry registry,
        CancellationToken ct)
    {
        var batch = session.CreateBatchQuery();
        var orgRead = batch.Load<Organization>(caller.OrgId);
        var hostsRead = UserDeviceStore.ListActiveWorkspaceHostsForOrg(batch, caller.OrgId);
        await batch.Execute(ct);

        var org = await orgRead;
        var allowWorkspaceHosts = org?.AllowWorkspaceHosts ?? true;
        var list = await hostsRead;

        var rows = list.Select(d =>
        {
            var live = registry.GetWorkspaceHostOverlay(d.Id);
            var roots = (live?.WorkspaceRoots ?? [])
                .Select(r => new AdminWorkspaceHostRootView(r.Alias, r.DisplayLeaf, r.IsGitRepo))
                .ToList();
            var acpAgents = (live?.AcpAgents ?? [])
                .Select(a => new AdminWorkspaceHostAcpAgentView(
                    a.Slug,
                    a.Preset,
                    a.DisplayName,
                    Healthy: live?.Online ?? false,
                    Error: null))
                .ToList();

            return new AdminWorkspaceHostView(
                d.Id,
                d.Name,
                NodeCrypto.ToSlug(d.Name, d.Id),
                d.TokenPrefix,
                live?.Os ?? d.Os,
                live?.Arch ?? d.Arch,
                live?.ClientVersion ?? d.ClientVersion,
                d.CreatedAt,
                d.LastSeenAt,
                live?.Online ?? false,
                live?.InGraceWindow ?? false,
                registry.IsPaused(d.Id),
                live?.ConnectedAt,
                (live?.WorkspacePosture ?? NodeWorkspacePosture.Scrubbed).ToString(),
                live?.AllowGitWorktrees ?? false,
                WorkspaceHostScopeView.From(d.HostScope),
                roots,
                acpAgents,
                live?.AllowGitClones ?? false,
                live?.CloneOnly ?? false);
        }).ToList();

        return new AdminWorkspaceHostsResponse(allowWorkspaceHosts, rows);
    }
}
