using Marten;
using Meshstead.Devices;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Devices;

public sealed record LoadedLanBridgeScopeUpdate(
    UserDevice? Bridge,
    IReadOnlySet<Guid> ValidOrgRoomIds);

public static class PutLanBridgeScopeEndpoint
{
    public static async Task<LoadedLanBridgeScopeUpdate> LoadAsync(
        Guid deviceId,
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct)
    {
        var batch = session.CreateBatchQuery();
        var bridgeRead = UserDeviceStore.FindById(batch, deviceId);
        var roomsRead = batch.Query<Room>()
            .Where(r => r.OrgId == caller.OrgId && !r.Archived && !r.Gone && r.DeletingAt == null)
            .Select(r => r.Id)
            .ToList();
        await batch.Execute(ct);

        var bridge = UserDeviceStore.FilterLanBridge(await bridgeRead, caller.OrgId);
        var roomIds = (await roomsRead).ToHashSet();
        return new LoadedLanBridgeScopeUpdate(bridge, roomIds);
    }

    public static ProblemDetails Validate(
        LanBridgeScopeInput? cmd,
        [NotBody] LoadedLanBridgeScopeUpdate loaded)
    {
        if (loaded.Bridge is null)
            return Refusals.NotFound();
        if (cmd is null)
            return Refusals.BadRequest("Scope payload is required.");
        if (!Enum.TryParse<LanBridgeRoomScopeMode>(cmd.RoomScope, ignoreCase: true, out var mode))
            return Refusals.BadRequest("Invalid roomScope. Expected 'AllOrgRooms' or 'SelectedRooms'.");
        if (mode == LanBridgeRoomScopeMode.SelectedRooms && cmd.AllowedRoomIds is { Count: > 0 } ids)
        {
            foreach (var id in ids)
            {
                if (!loaded.ValidOrgRoomIds.Contains(id))
                    return Refusals.BadRequest($"Room '{id}' was not found in this organization.");
            }
        }
        return WolverineContinue.NoProblems;
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/admin/bridges/{deviceId:guid}/scope")]
    public static (LanBridgeScopeView, Update<UserDevice>) Put(
        LanBridgeScopeInput cmd,
        [NotBody] LoadedLanBridgeScopeUpdate loaded)
    {
        var bridge = loaded.Bridge!;
        var mode = Enum.Parse<LanBridgeRoomScopeMode>(cmd.RoomScope, ignoreCase: true);
        var nextScope = new LanBridgeScope
        {
            RoomScope = mode,
            AllowedRoomIds = mode == LanBridgeRoomScopeMode.SelectedRooms
                ? (cmd.AllowedRoomIds?.Distinct().ToList() ?? [])
                : [],
            AllowScheduledJobs = cmd.AllowScheduledJobs,
            AllowExternalChannels = cmd.AllowExternalChannels,
            AllowSubagents = cmd.AllowSubagents,
        };
        bridge.BridgeScope = nextScope;
        return (LanBridgeScopeView.From(nextScope), Storage.Update(bridge));
    }
}
