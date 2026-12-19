using Marten;
using Meshstead.Boards;
using Meshstead.Devices;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Auth;
using Meshstead.WorkspaceBindings;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;
using Wolverine.Marten;

namespace Meshstead.Web.Devices;

public sealed record LoadedWorkspaceHostScopeUpdate(
    UserDevice? Host,
    IReadOnlySet<Guid> ValidOrgRoomIds,
    IReadOnlySet<Guid> ValidOrgBoardIds,
    IReadOnlyList<WorkspaceBinding> HostBindings,
    IReadOnlyList<Guid> AdminIds);

public static class PutWorkspaceHostScopeEndpoint
{
    public static async Task<LoadedWorkspaceHostScopeUpdate> LoadAsync(
        Guid deviceId,
        [NotBody] Person caller,
        IQuerySession session,
        WorkspaceBindingStore bindings,
        CancellationToken ct)
    {
        var batch = session.CreateBatchQuery();
        var hostRead = UserDeviceStore.FindById(batch, deviceId);
        var roomsRead = batch.Query<Room>()
            .Where(r => r.OrgId == caller.OrgId && r.Kind == RoomKind.Shared && r.ArchivedAt == null && r.DeletingAt == null)
            .Select(r => r.Id)
            .ToList();
        var boardsRead = batch.Query<WorkBoard>()
            .Where(b => b.OrgId == caller.OrgId && !b.Archived)
            .Select(b => b.Id)
            .ToList();
        var adminsRead = batch.Query<Person>()
            .Where(p => p.OrgId == caller.OrgId && p.DisabledAt == null && p.Role == OrgRole.Admin)
            .Select(p => p.Id)
            .ToList();
        await batch.Execute(ct);

        var host = UserDeviceStore.FilterWorkspaceHost(await hostRead, caller.OrgId);
        var hostBindings = host is not null
            ? await bindings.ListByDeviceAsync(caller.OrgId, host.Id, ct)
            : [];

        return new LoadedWorkspaceHostScopeUpdate(
            host,
            (await roomsRead).ToHashSet(),
            (await boardsRead).ToHashSet(),
            hostBindings,
            await adminsRead);
    }

    public static ProblemDetails Validate(
        WorkspaceHostScopeInput? cmd,
        [NotBody] LoadedWorkspaceHostScopeUpdate loaded)
    {
        if (loaded.Host is null)
            return Refusals.NotFound();
        if (cmd is null)
            return Refusals.BadRequest("Scope payload is required.");
        if (!Enum.TryParse<LanBridgeRoomScopeMode>(cmd.RoomScope, ignoreCase: true, out var mode))
            return Refusals.BadRequest("Invalid roomScope. Expected 'AllOrgRooms' or 'SelectedRooms'.");
        if (mode == LanBridgeRoomScopeMode.SelectedRooms && cmd.AllowedRoomIds is { Count: > 0 } roomIds)
        {
            foreach (var id in roomIds)
            {
                if (!loaded.ValidOrgRoomIds.Contains(id))
                    return Refusals.BadRequest($"Room '{id}' was not found in this organization.");
            }
        }
        if (cmd.AllowedBoardIds is { Count: > 0 } boardIds)
        {
            foreach (var id in boardIds)
            {
                if (!loaded.ValidOrgBoardIds.Contains(id))
                    return Refusals.BadRequest($"Board '{id}' was not found in this organization.");
            }
        }
        return WolverineContinue.NoProblems;
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/admin/workspace-hosts/{deviceId:guid}/scope")]
    public static (WorkspaceHostScopeView, IEnumerable<IMartenOp>, OutgoingMessages) Put(
        WorkspaceHostScopeInput cmd,
        [NotBody] Person caller,
        [NotBody] LoadedWorkspaceHostScopeUpdate loaded,
        HttpContext httpContext,
        HubNodeApprovalNotifier notifier,
        TimeProvider clock)
    {
        var host = loaded.Host!;
        var nextScope = CreateWorkspaceHostPairCodeEndpoint.BuildScope(cmd);
        host.HostScope = nextScope;

        var audit = OrgAudit.Of(caller.OrgId, OrgAuditKind.LanBridgesToggled, caller.Id, clock.GetUtcNow());
        List<IMartenOp> ops = [MartenOps.Update(host), MartenOps.Insert(audit)];
        OutgoingMessages outgoing = [];

        foreach (var b in loaded.HostBindings)
        {
            if (b.RoomId is { } roomId && !WorkspaceHostAccess.IsRoomAllowed(roomId, nextScope))
            {
                ops.Add(MartenOps.Delete<WorkspaceBinding>(b.Id));
                outgoing.Add(new CleanupNodeWorkspace(
                    b.OrgId,
                    b.OwnerPersonId,
                    b.DeviceId,
                    b.WorkspaceKey,
                    (int)b.TargetKind,
                    b.RootAlias));
            }
        }

        var notifyIds = loaded.AdminIds.ToArray();
        httpContext.Response.OnCompleted(() =>
            notifier.NotifyPeopleDevicesChangedAsync(notifyIds, CancellationToken.None));

        return (WorkspaceHostScopeView.From(nextScope), ops, outgoing);
    }
}
