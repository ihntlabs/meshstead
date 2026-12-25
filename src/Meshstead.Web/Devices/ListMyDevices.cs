using Marten;
using Meshstead.Agents;
using Meshstead.Devices;
using Meshstead.NodeProtocol;
using Meshstead.Orgs;
using Wolverine.Http;

namespace Meshstead.Web.Devices;

public sealed record UserDeviceMcpServerView(
    string Slug,
    string Name,
    string Posture,
    int ToolCount,
    bool Healthy);

public sealed record AdvertisedWorkspaceRootView(
    string Alias,
    bool IsGitRepo,
    string DisplayLeaf);

public sealed record AdvertisedAcpAgentView(
    string Slug,
    string Preset,
    string DisplayName,
    string AgentId,
    string? DefaultRootAlias);

public sealed record UserDeviceView(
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
    string FilesPosture,
    string ShellPosture,
    int AllowedRootCount,
    DateTimeOffset? ConnectedAt,
    bool Paused = false,
    string ScreenPosture = "Off",
    string CuaPosture = "Off",
    IReadOnlyList<UserDeviceMcpServerView>? McpServers = null,
    string WorkspacePosture = "Scrubbed",
    bool AllowGitWorktrees = true,
    IReadOnlyList<AdvertisedWorkspaceRootView>? WorkspaceRoots = null,
    IReadOnlyList<AdvertisedAcpAgentView>? AcpAgents = null,
    bool AllowGitClones = true,
    bool CloneOnly = false);

public sealed record MyDevicesResponse(
    bool AllowPersonalDevices,
    IReadOnlyList<UserDeviceView> Devices);

public static class ListMyDevicesEndpoint
{
    [WolverineGet("/api/me/devices")]
    public static async Task<MyDevicesResponse> Get(
        [NotBody] Person caller,
        IQuerySession session,
        NodeConnectionRegistry registry,
        CancellationToken ct)
    {
        var batch = session.CreateBatchQuery();
        var orgRead = batch.Load<Organization>(caller.OrgId);
        var devicesRead = UserDeviceStore.ListActiveForPerson(batch, caller.OrgId, caller.Id);
        await batch.Execute(ct);

        var org = await orgRead;
        var allowPersonalDevices = org?.AllowPersonalDevices ?? true;
        var list = await devicesRead;

        var rows = list.Select(d =>
        {
            var live = registry.GetLiveOverlay(d.Id);
            var ws = registry.GetWorkspaceSnapshot(d.Id);
            return new UserDeviceView(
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
                (live?.FilesPosture ?? NodeBridgeFilesPosture.Off).ToString(),
                (live?.ShellPosture ?? NodeBridgeShellPosture.Off).ToString(),
                live?.AllowedRootCount ?? 0,
                live?.ConnectedAt,
                registry.IsPaused(d.Id),
                (live?.ScreenPosture ?? NodeBridgeScreenPosture.Off).ToString(),
                (live?.CuaPosture ?? NodeBridgeCuaPosture.Off).ToString(),
                live?.McpServers?
                    .Select(m => new UserDeviceMcpServerView(
                        m.Slug,
                        m.Name,
                        m.Posture,
                        m.Tools?.Count ?? 0,
                        m.Healthy))
                    .ToList(),
                (ws?.WorkspacePosture ?? NodeWorkspacePosture.Scrubbed).ToString(),
                ws?.AllowGitWorktrees ?? true,
                ws?.WorkspaceRoots
                    .Select(r => new AdvertisedWorkspaceRootView(r.Alias, r.IsGitRepo, r.DisplayLeaf))
                    .ToList(),
                ws?.AcpAgents?
                    .Select(a => new AdvertisedAcpAgentView(
                        a.Slug,
                        a.Preset,
                        a.DisplayName,
                        ExternalAgentIds.ForPersonalNode(d.Id, a.Slug),
                        a.DefaultRootAlias))
                    .ToList(),
                ws?.AllowGitClones ?? true,
                ws?.CloneOnly ?? false);
        }).ToList();

        return new MyDevicesResponse(allowPersonalDevices, rows);
    }
}
