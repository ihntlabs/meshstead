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
    IReadOnlyList<EligibleWorkspaceDeviceView> EligibleDevices);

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

    public static IReadOnlyList<EligibleWorkspaceDeviceView> BuildEligibleDevices(
        IReadOnlyList<UserDevice> devices,
        NodeConnectionRegistry registry)
    {
        var result = new List<EligibleWorkspaceDeviceView>(devices.Count);
        foreach (var d in devices)
        {
            if (d.Kind != NodeDeviceKind.Personal || d.RevokedAt is not null)
                continue;

            var snapshot = registry.GetWorkspaceSnapshot(d.Id);
            var roots = snapshot?.WorkspaceRoots
                .Select(r => new AdvertisedWorkspaceRootView(r.Alias, r.IsGitRepo, r.DisplayLeaf))
                .ToList() ?? [];
            result.Add(new EligibleWorkspaceDeviceView(
                d.Id,
                d.Name,
                snapshot?.Online ?? false,
                registry.IsPaused(d.Id),
                (snapshot?.WorkspacePosture ?? NodeWorkspacePosture.Scrubbed).ToString(),
                snapshot?.AllowGitWorktrees ?? true,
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
        NodeConnectionRegistry registry)
    {
        var eligible = BuildEligibleDevices(devices, registry);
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
                eligible);
        }

        var device = devices.FirstOrDefault(d => d.Id == binding.DeviceId);
        var snapshot = registry.GetWorkspaceSnapshot(binding.DeviceId);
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
            eligible);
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
        var devicesRead = UserDeviceStore.ListActiveForPerson(batch, caller.OrgId, caller.Id);
        await batch.Execute(ct);

        var room = await roomRead;
        if (!WorkspaceBindingViews.IsEligiblePrivateOneToOne(room, caller))
            return (Refusals.NotFound(), null);

        var org = await orgRead;
        var devices = await devicesRead;
        var workspaceKey = WorkspaceKey.ForPerson(caller.Id, room!.Agents[0]);
        var existing = await bindings.GetAsync(caller.OrgId, workspaceKey, ct);

        var view = WorkspaceBindingViews.Build(
            workspaceKey,
            existing,
            org?.AllowPersonalDevices ?? true,
            org?.AllowDirectNodeWorkspaces ?? true,
            devices,
            registry);

        return (WolverineContinue.NoProblems, view);
    }

    [NonTransactional]
    [WolverineGet("/api/rooms/{roomId:guid}/workspace-binding")]
    public static RoomWorkspaceBindingView Get([NotBody] RoomWorkspaceBindingView view) => view;
}
