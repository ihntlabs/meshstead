using Marten;
using Meshstead.Devices;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Wolverine.Http;

namespace Meshstead.Web.Devices;

public sealed record LanBridgeScopeView(
    string RoomScope,
    IReadOnlyList<Guid> AllowedRoomIds,
    bool AllowScheduledJobs,
    bool AllowExternalChannels,
    bool AllowSubagents)
{
    public static LanBridgeScopeView From(LanBridgeScope? scope)
    {
        var s = scope ?? new LanBridgeScope();
        return new LanBridgeScopeView(
            s.RoomScope.ToString(),
            s.AllowedRoomIds,
            s.AllowScheduledJobs,
            s.AllowExternalChannels,
            s.AllowSubagents);
    }
}

public sealed record AdminLanBridgeServiceView(
    string Type,
    string Slug,
    string Name,
    bool Healthy,
    bool ReadOnly,
    string? Error);

public sealed record AdminLanBridgeMcpServerView(
    string Slug,
    string Name,
    string Posture,
    bool VisionOnly,
    bool Healthy,
    string? Error,
    int ToolCount);

public sealed record AdminLanBridgeView(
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
    LanBridgeScopeView Scope,
    IReadOnlyList<AdminLanBridgeServiceView> Services,
    IReadOnlyList<AdminLanBridgeMcpServerView> McpServers);

public sealed record AdminLanBridgesResponse(
    bool AllowLanBridges,
    IReadOnlyList<AdminLanBridgeView> Bridges);

public static class ListAdminLanBridgesEndpoint
{
    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/bridges")]
    public static async Task<AdminLanBridgesResponse> Get(
        [NotBody] Person caller,
        IQuerySession session,
        NodeConnectionRegistry registry,
        CancellationToken ct)
    {
        var batch = session.CreateBatchQuery();
        var orgRead = batch.Load<Organization>(caller.OrgId);
        var bridgesRead = UserDeviceStore.ListActiveLanBridgesForOrg(batch, caller.OrgId);
        await batch.Execute(ct);

        var org = await orgRead;
        var allowLanBridges = org?.AllowLanBridges ?? true;
        var list = await bridgesRead;

        var rows = list.Select(d =>
        {
            var live = registry.GetLanBridgeOverlay(d.Id);
            var services = (live?.Services ?? [])
                .Select(s => new AdminLanBridgeServiceView(s.Type, s.Slug, s.Name, s.Healthy, s.ReadOnly, s.Error))
                .ToList();
            var mcps = (live?.McpServers ?? [])
                .Select(m => new AdminLanBridgeMcpServerView(m.Slug, m.Name, m.Posture, m.VisionOnly, m.Healthy, m.Error, m.Tools?.Count ?? 0))
                .ToList();

            return new AdminLanBridgeView(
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
                LanBridgeScopeView.From(d.BridgeScope),
                services,
                mcps);
        }).ToList();

        return new AdminLanBridgesResponse(allowLanBridges, rows);
    }
}
