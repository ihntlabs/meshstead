using Marten;
using Meshstead.Devices;
using Meshstead.NodeProtocol;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Web.Devices;
using Meshstead.WorkspaceBindings;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Attributes;
using Wolverine.Http;

namespace Meshstead.Web.WorkspaceBindings;

public sealed record EligibleWorkspaceDeviceView(
    Guid Id,
    string Name,
    bool Online,
    bool Paused,
    string WorkspacePosture,
    bool AllowGitWorktrees,
    IReadOnlyList<AdvertisedWorkspaceRootView> Roots);

public sealed record RoomWorkspaceBindingView(
    string WorkspaceKey,
    string TargetKind,
    Guid? DeviceId,
    string? DeviceName,
    bool DeviceOnline,
    bool DevicePaused,
    string? DevicePosture,
    string? RootAlias,
    string? DisplayLeaf,
    string? WorktreeBranch,
    string GitCheckpointMode,
    bool AllowPersonalDevices,
    bool AllowDirectNodeWorkspaces,
    IReadOnlyList<EligibleWorkspaceDeviceView> EligibleDevices,
    bool IsSharedRoom = false,
    bool CanManageBinding = true,
    bool AllowWorkspaceHosts = true);

internal static class WorkspaceBindingViews
{
    public static string ToTargetKindWire(WorkspaceTargetKind kind) => kind switch
    {
        WorkspaceTargetKind.NodeWorktree => "node_worktree",
        WorkspaceTargetKind.NodeDirect => "node_direct",
        _ => "managed_sandbox",
    };

    public static bool TryParseTargetKind(string? raw, out WorkspaceTargetKind kind)
    {
        switch (raw?.Trim())
        {
            case "managed_sandbox":
                kind = WorkspaceTargetKind.ManagedSandbox;
                return true;
            case "node_worktree":
                kind = WorkspaceTargetKind.NodeWorktree;
                return true;
            case "node_direct":
                kind = WorkspaceTargetKind.NodeDirect;
                return true;
            default:
                kind = WorkspaceTargetKind.ManagedSandbox;
                return false;
        }
    }

    public static string ToCheckpointWire(GitCheckpointMode mode) => mode switch
    {
        GitCheckpointMode.GitStash => "git_stash",
        _ => "off",
    };

    public static bool TryParseCheckpointMode(string? raw, out GitCheckpointMode mode)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Trim() == "off")
        {
            mode = GitCheckpointMode.Off;
            return true;
        }

        if (raw.Trim() == "git_stash")
        {
            mode = GitCheckpointMode.GitStash;
            return true;
        }

        mode = GitCheckpointMode.Off;
        return false;
    }

    public static bool IsEligiblePrivateOneToOne(Room? room, Person caller) =>
        room is not null
        && room.OrgId == caller.OrgId
        && !room.Gone
        && !room.Archived
        && room.Kind == RoomKind.Private
        && room.Agents.Count == 1
        && room.People.Contains(caller.Id);

    public static bool IsAccessibleSharedRoom(Room? room, Person caller) =>
        room is not null
        && room.OrgId == caller.OrgId
        && !room.Gone
        && !room.Archived
        && room.Kind == RoomKind.Shared
        && room.People.Contains(caller.Id);

    public static IReadOnlyList<EligibleWorkspaceDeviceView> BuildEligibleDevices(
        IReadOnlyList<UserDevice> devices,
        NodeConnectionRegistry registry,
        bool isSharedRoom = false,
        bool includeEligible = true)
    {
        if (!includeEligible)
            return [];

        var result = new List<EligibleWorkspaceDeviceView>(devices.Count);
        foreach (var d in devices)
        {
            var expectedKind = isSharedRoom ? NodeDeviceKind.WorkspaceHost : NodeDeviceKind.Personal;
            if (d.Kind != expectedKind || d.RevokedAt is not null)
                continue;

            var snapshot = isSharedRoom
                ? registry.GetWorkspaceHostSnapshot(d.Id)
                : registry.GetWorkspaceSnapshot(d.Id);
            var roots = snapshot?.WorkspaceRoots
                .Select(r => new AdvertisedWorkspaceRootView(r.Alias, r.IsGitRepo, r.DisplayLeaf))
                .ToList() ?? [];
            result.Add(new EligibleWorkspaceDeviceView(
                d.Id,
                d.Name,
                snapshot?.Online ?? false,
                registry.IsPaused(d.Id),
                (snapshot?.WorkspacePosture ?? NodeWorkspacePosture.Scrubbed).ToString(),
                snapshot?.AllowGitWorktrees ?? (isSharedRoom ? false : true),
                roots));
        }

        return result;
    }

    public static RoomWorkspaceBindingView Build(
        string workspaceKey,
        WorkspaceBinding? binding,
        bool allowPersonalDevices,
        bool allowDirectNodeWorkspaces,
        IReadOnlyList<UserDevice> devices,
        NodeConnectionRegistry registry,
        bool isSharedRoom = false,
        bool canManageBinding = true,
        bool allowWorkspaceHosts = true,
        bool includeEligible = true)
    {
        var eligible = BuildEligibleDevices(devices, registry, isSharedRoom, includeEligible);
        if (binding is null || binding.TargetKind == WorkspaceTargetKind.ManagedSandbox)
        {
            return new RoomWorkspaceBindingView(
                workspaceKey,
                "managed_sandbox",
                DeviceId: null,
                DeviceName: null,
                DeviceOnline: false,
                DevicePaused: false,
                DevicePosture: null,
                RootAlias: null,
                DisplayLeaf: null,
                WorktreeBranch: null,
                GitCheckpointMode: "off",
                allowPersonalDevices,
                allowDirectNodeWorkspaces,
                eligible,
                IsSharedRoom: isSharedRoom,
                CanManageBinding: canManageBinding,
                AllowWorkspaceHosts: allowWorkspaceHosts);
        }

        var device = devices.FirstOrDefault(d => d.Id == binding.DeviceId);
        var snapshot = isSharedRoom
            ? registry.GetWorkspaceHostSnapshot(binding.DeviceId)
            : registry.GetWorkspaceSnapshot(binding.DeviceId);
        var advertisedRoot = snapshot?.WorkspaceRoots
            .FirstOrDefault(r => string.Equals(r.Alias, binding.RootAlias, StringComparison.Ordinal));

        return new RoomWorkspaceBindingView(
            workspaceKey,
            ToTargetKindWire(binding.TargetKind),
            binding.DeviceId,
            device?.Name ?? snapshot?.Name,
            snapshot?.Online ?? false,
            registry.IsPaused(binding.DeviceId),
            (snapshot?.WorkspacePosture ?? NodeWorkspacePosture.Scrubbed).ToString(),
            binding.RootAlias,
            advertisedRoot?.DisplayLeaf ?? binding.RootAlias,
            binding.WorktreeBranch,
            ToCheckpointWire(binding.GitCheckpointMode),
            allowPersonalDevices,
            allowDirectNodeWorkspaces,
            eligible,
            IsSharedRoom: isSharedRoom,
            CanManageBinding: canManageBinding,
            AllowWorkspaceHosts: allowWorkspaceHosts);
    }
}

[NonTransactional]
public static class GetRoomWorkspaceBindingEndpoint
{
    public static async Task<(ProblemDetails, RoomWorkspaceBindingView?)> LoadAsync(
        Guid roomId,
        [NotBody] Person caller,
        IQuerySession session,
        WorkspaceBindingStore bindings,
        NodeConnectionRegistry registry,
        CancellationToken ct)
    {
        var batch = session.CreateBatchQuery();
        var roomRead = batch.Load<Room>(roomId);
        var orgRead = batch.Load<Organization>(caller.OrgId);
        var personalDevicesRead = UserDeviceStore.ListActiveForPerson(batch, caller.OrgId, caller.Id);
        var workspaceHostsRead = UserDeviceStore.ListActiveWorkspaceHostsForOrg(batch, caller.OrgId);
        await batch.Execute(ct);

        var room = await roomRead;
        var org = await orgRead;
        var allowPersonalDevices = org?.AllowPersonalDevices ?? true;
        var allowDirectNodeWorkspaces = org?.AllowDirectNodeWorkspaces ?? true;
        var allowWorkspaceHosts = org?.AllowWorkspaceHosts ?? true;

        if (WorkspaceBindingViews.IsEligiblePrivateOneToOne(room, caller))
        {
            var devices = await personalDevicesRead;
            var workspaceKey = WorkspaceKey.ForPerson(caller.Id, room!.Agents[0]);
            var existing = await bindings.GetAsync(caller.OrgId, workspaceKey, ct);

            var view = WorkspaceBindingViews.Build(
                workspaceKey,
                existing,
                allowPersonalDevices,
                allowDirectNodeWorkspaces,
                devices,
                registry,
                isSharedRoom: false,
                canManageBinding: true,
                allowWorkspaceHosts: allowWorkspaceHosts,
                includeEligible: true);

            return (WolverineContinue.NoProblems, view);
        }

        if (WorkspaceBindingViews.IsAccessibleSharedRoom(room, caller))
        {
            var isAdmin = caller.Role == OrgRole.Admin;
            var allHosts = await workspaceHostsRead;
            var scopedHosts = allHosts
                .Where(h => WorkspaceHostAccess.IsRoomAllowed(room!.Id, h.HostScope))
                .ToList();
            var workspaceKey = WorkspaceKey.ForRoom(room!.Id);
            var existing = await bindings.GetForRoomAsync(caller.OrgId, room.Id, ct);

            var deviceLookup = isAdmin
                ? scopedHosts
                : allHosts;

            var view = WorkspaceBindingViews.Build(
                workspaceKey,
                existing,
                allowPersonalDevices,
                allowDirectNodeWorkspaces,
                deviceLookup,
                registry,
                isSharedRoom: true,
                canManageBinding: isAdmin,
                allowWorkspaceHosts: allowWorkspaceHosts,
                includeEligible: isAdmin && allowWorkspaceHosts);

            return (WolverineContinue.NoProblems, view);
        }

        return (Refusals.NotFound(), null);
    }

    [NonTransactional]
    [WolverineGet("/api/rooms/{roomId:guid}/workspace-binding")]
    public static RoomWorkspaceBindingView Get([NotBody] RoomWorkspaceBindingView view) => view;
}
