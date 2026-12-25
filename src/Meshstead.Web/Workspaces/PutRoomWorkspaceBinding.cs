using Marten;
using Meshstead.Devices;
using Meshstead.Messages;
using Meshstead.NodeProtocol;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools.Subagents;
using Meshstead.Web.Devices;
using Meshstead.WorkspaceBindings;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;
using Wolverine.Marten;

namespace Meshstead.Web.WorkspaceBindings;

public sealed record PutRoomWorkspaceBindingRequest(
    string TargetKind,
    Guid? DeviceId = null,
    string? RootAlias = null,
    string? WorktreeBranch = null,
    string? GitCheckpointMode = null,
    Guid? SshTargetId = null);

public sealed record RoomWorkspaceBindingContext(
    string WorkspaceKey,
    bool IsSharedRoom,
    Guid? RoomId,
    bool AllowPersonalDevices,
    bool AllowDirectNodeWorkspaces,
    bool AllowWorkspaceHosts,
    bool AllowSshWorkspaces,
    bool AllowPersonalSshWorkspaces,
    IReadOnlyList<UserDevice> Devices,
    IReadOnlyList<SshWorkspaceTarget> SshTargets,
    WorkspaceBinding? Existing);

public static class PutRoomWorkspaceBindingEndpoint
{
    public static async Task<(ProblemDetails, RoomWorkspaceBindingContext?)> LoadAsync(
        Guid roomId,
        [NotBody] Person caller,
        IQuerySession session,
        WorkspaceBindingStore bindings,
        SshWorkspaceTargetStore sshTargets,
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
        var allowSshWorkspaces = org?.AllowSshWorkspaces ?? true;
        var allowPersonalSshWorkspaces = org?.AllowPersonalSshWorkspaces ?? true;

        if (WorkspaceBindingViews.IsEligiblePrivateOneToOne(room, caller))
        {
            var devices = (await personalDevicesRead)
                .Where(d => d.Kind == NodeDeviceKind.Personal && d.RevokedAt is null)
                .ToList();
            var personalSsh = await sshTargets.ListPersonalAsync(caller.OrgId, caller.Id, ct);
            var workspaceKey = WorkspaceKey.ForPerson(caller.Id, room!.Agents[0]);
            var existing = await bindings.GetAsync(caller.OrgId, workspaceKey, ct);

            return (
                WolverineContinue.NoProblems,
                new RoomWorkspaceBindingContext(
                    workspaceKey,
                    IsSharedRoom: false,
                    RoomId: null,
                    allowPersonalDevices,
                    allowDirectNodeWorkspaces,
                    allowWorkspaceHosts,
                    allowSshWorkspaces,
                    allowPersonalSshWorkspaces,
                    devices,
                    personalSsh,
                    existing));
        }

        if (WorkspaceBindingViews.IsAccessibleSharedRoom(room, caller))
        {
            if (caller.Role != OrgRole.Admin)
                return (Refusals.Forbidden(), null);

            var hosts = (await workspaceHostsRead)
                .Where(h => h.Kind == NodeDeviceKind.WorkspaceHost && h.RevokedAt is null)
                .ToList();
            var orgSsh = await sshTargets.ListOrgSharedAsync(caller.OrgId, ct);
            var workspaceKey = WorkspaceKey.ForRoom(room!.Id);
            var existing = await bindings.GetForRoomAsync(caller.OrgId, room.Id, ct);

            return (
                WolverineContinue.NoProblems,
                new RoomWorkspaceBindingContext(
                    workspaceKey,
                    IsSharedRoom: true,
                    RoomId: room.Id,
                    allowPersonalDevices,
                    allowDirectNodeWorkspaces,
                    allowWorkspaceHosts,
                    allowSshWorkspaces,
                    allowPersonalSshWorkspaces,
                    hosts,
                    orgSsh,
                    existing));
        }

        return (Refusals.NotFound(), null);
    }

    public static ProblemDetails Validate(
        PutRoomWorkspaceBindingRequest? cmd,
        [NotBody] RoomWorkspaceBindingContext ctx,
        NodeConnectionRegistry registry)
    {
        if (cmd is null || !WorkspaceBindingViews.TryParseTargetKind(cmd.TargetKind, out var targetKind))
            return Refusals.BadRequest("targetKind must be 'managed_sandbox', 'node_clone', 'node_worktree', 'node_direct', or 'ssh_host'.");

        if (!WorkspaceBindingViews.TryParseCheckpointMode(cmd.GitCheckpointMode, out _))
            return Refusals.BadRequest("gitCheckpointMode must be 'off' or 'git_stash'.");

        if (targetKind == WorkspaceTargetKind.ManagedSandbox)
            return WolverineContinue.NoProblems;

        if (targetKind == WorkspaceTargetKind.SshHost)
        {
            if (!ctx.AllowSshWorkspaces)
                return new ProblemDetails { Status = StatusCodes.Status403Forbidden, Title = SshWorkspaceTargetAccess.DisabledRefusal };
            if (!ctx.IsSharedRoom && !ctx.AllowPersonalSshWorkspaces)
                return new ProblemDetails { Status = StatusCodes.Status403Forbidden, Title = SshWorkspaceTargetAccess.PersonalDisabledRefusal };
            if (cmd.SshTargetId is not { } sshTargetId || sshTargetId == Guid.Empty)
                return Refusals.BadRequest("Select an SSH workspace target.");

            var ssh = ctx.SshTargets.FirstOrDefault(t => t.Id == sshTargetId);
            if (ssh is null)
                return Refusals.NotFound();

            if (ctx.IsSharedRoom && ctx.RoomId is { } sharedSshRoomId && !WorkspaceHostAccess.IsRoomAllowed(sharedSshRoomId, ssh.HostScope))
            {
                return new ProblemDetails
                {
                    Status = StatusCodes.Status403Forbidden,
                    Title = SshWorkspaceTargetAccess.RoomNotAllowedRefusal,
                };
            }

            return WolverineContinue.NoProblems;
        }

        if (ctx.IsSharedRoom)
        {
            if (!ctx.AllowWorkspaceHosts)
                return new ProblemDetails { Status = StatusCodes.Status403Forbidden, Title = WorkspaceHostAccess.DisabledRefusal };
        }
        else if (!ctx.AllowPersonalDevices)
        {
            return new ProblemDetails { Status = StatusCodes.Status403Forbidden, Title = NodeAccess.OrgDisabledRefusal };
        }

        if (targetKind == WorkspaceTargetKind.NodeDirect && !ctx.AllowDirectNodeWorkspaces)
            return new ProblemDetails { Status = StatusCodes.Status403Forbidden, Title = "Direct (unsandboxed) node workspaces are disabled by your organization administrator." };

        if (cmd.DeviceId is not { } deviceId || deviceId == Guid.Empty)
            return Refusals.BadRequest(ctx.IsSharedRoom ? "Select a workspace host." : "Select a paired personal device.");

        var device = ctx.Devices.FirstOrDefault(d => d.Id == deviceId);
        if (device is null)
            return Refusals.NotFound();

        if (ctx.IsSharedRoom && ctx.RoomId is { } sharedRoomId && !WorkspaceHostAccess.IsRoomAllowed(sharedRoomId, device.HostScope))
        {
            return new ProblemDetails
            {
                Status = StatusCodes.Status403Forbidden,
                Title = WorkspaceHostAccess.RoomNotAllowedRefusal,
            };
        }

        var snapshot = ctx.IsSharedRoom
            ? registry.GetWorkspaceHostSnapshot(deviceId)
            : registry.GetWorkspaceSnapshot(deviceId);
        if (snapshot is null || !snapshot.Online)
            return Refusals.BadRequest($"Device '{device.Name}' is offline. Reconnect it before binding this workspace.");

        if (!NodeWorkspaceAlias.TryNormalize(cmd.RootAlias, out var alias))
            return Refusals.BadRequest("Select a valid workspace root alias.");

        var root = snapshot.WorkspaceRoots.FirstOrDefault(r => string.Equals(r.Alias, alias, StringComparison.Ordinal));
        if (root is null)
            return Refusals.BadRequest($"Device '{device.Name}' does not advertise workspace root '{alias}'.");

        if (snapshot.CloneOnly && targetKind != WorkspaceTargetKind.NodeClone)
            return Refusals.BadRequest($"Device '{device.Name}' is running in --clone isolation mode; only 'node_clone' bindings are permitted.");

        if (targetKind == WorkspaceTargetKind.NodeClone)
        {
            if (!snapshot.AllowGitClones)
                return Refusals.BadRequest($"Device '{device.Name}' has Git clones disabled in policy.json.");

            if (!root.IsGitRepo)
                return Refusals.BadRequest($"Workspace root '{alias}' is not a Git repository.");
        }

        if (targetKind == WorkspaceTargetKind.NodeWorktree)
        {
            if (!snapshot.AllowGitWorktrees)
                return Refusals.BadRequest($"Device '{device.Name}' has Git worktrees disabled in policy.json.");

            if (!root.IsGitRepo)
                return Refusals.BadRequest($"Workspace root '{alias}' is not a Git repository.");
        }

        return WolverineContinue.NoProblems;
    }

    [WolverinePut("/api/rooms/{roomId:guid}/workspace-binding")]
    public static async Task<(RoomWorkspaceBindingView, IMartenOp, OutgoingMessages)> Put(
        PutRoomWorkspaceBindingRequest cmd,
        [NotBody] Person caller,
        [NotBody] RoomWorkspaceBindingContext ctx,
        IQuerySession session,
        NodeConnectionRegistry registry,
        TimeProvider clock,
        CancellationToken ct)
    {
        WorkspaceBindingViews.TryParseTargetKind(cmd.TargetKind, out var targetKind);
        WorkspaceBindingViews.TryParseCheckpointMode(cmd.GitCheckpointMode, out var checkpointMode);

        OutgoingMessages outgoing = [];
        var prev = ctx.Existing;
        var eligibleDevices = ctx.IsSharedRoom && ctx.RoomId is { } rid
            ? ctx.Devices.Where(d => WorkspaceHostAccess.IsRoomAllowed(rid, d.HostScope)).ToList()
            : ctx.Devices;
        var eligibleSsh = ctx.IsSharedRoom && ctx.RoomId is { } sshRid
            ? ctx.SshTargets.Where(t => WorkspaceHostAccess.IsRoomAllowed(sshRid, t.HostScope)).ToList()
            : ctx.SshTargets;
        var includeEligibleSsh = ctx.IsSharedRoom
            ? ctx.AllowSshWorkspaces
            : ctx.AllowSshWorkspaces && ctx.AllowPersonalSshWorkspaces;

        if (targetKind == WorkspaceTargetKind.ManagedSandbox)
        {
            IMartenOp deleteOp = MartenOps.Nothing();
            if (prev is not null)
            {
                deleteOp = MartenOps.Delete<WorkspaceBinding>(prev.Id);
                if (prev.TargetKind != WorkspaceTargetKind.SshHost)
                {
                    outgoing.Add(new CleanupNodeWorkspace(
                        prev.OrgId,
                        prev.OwnerPersonId,
                        prev.DeviceId,
                        prev.WorkspaceKey,
                        (int)prev.TargetKind,
                        prev.RootAlias));
                }
            }

            var clearedView = WorkspaceBindingViews.Build(
                ctx.WorkspaceKey,
                binding: null,
                ctx.AllowPersonalDevices,
                ctx.AllowDirectNodeWorkspaces,
                eligibleDevices,
                registry,
                isSharedRoom: ctx.IsSharedRoom,
                canManageBinding: true,
                allowWorkspaceHosts: ctx.AllowWorkspaceHosts,
                includeEligible: !ctx.IsSharedRoom || ctx.AllowWorkspaceHosts,
                sshTargets: eligibleSsh,
                allowSshWorkspaces: ctx.AllowSshWorkspaces,
                allowPersonalSshWorkspaces: ctx.AllowPersonalSshWorkspaces,
                includeEligibleSsh: includeEligibleSsh);
            return (clearedView, deleteOp, outgoing);
        }

        var now = clock.GetUtcNow();
        if (targetKind == WorkspaceTargetKind.SshHost)
        {
            var sshIncoming = new WorkspaceBinding
            {
                Id = prev?.Id ?? Guid.NewGuid(),
                OrgId = caller.OrgId,
                WorkspaceKey = ctx.WorkspaceKey,
                TargetKind = WorkspaceTargetKind.SshHost,
                OwnerPersonId = caller.Id,
                RoomId = ctx.IsSharedRoom ? ctx.RoomId : null,
                DeviceId = Guid.Empty,
                SshTargetId = cmd.SshTargetId!.Value,
                RootAlias = "",
                WorktreeBranch = null,
                GitCheckpointMode = checkpointMode,
                CreatedAt = now,
                UpdatedAt = now,
            };

            var sshSaveOp = await WorkspaceBindingStore.SaveOpAsync(session, sshIncoming, ct);
            if (prev is not null && prev.TargetKind != WorkspaceTargetKind.SshHost)
            {
                outgoing.Add(new CleanupNodeWorkspace(
                    prev.OrgId,
                    prev.OwnerPersonId,
                    prev.DeviceId,
                    prev.WorkspaceKey,
                    (int)prev.TargetKind,
                    prev.RootAlias));
            }

            var sshView = WorkspaceBindingViews.Build(
                ctx.WorkspaceKey,
                sshIncoming,
                ctx.AllowPersonalDevices,
                ctx.AllowDirectNodeWorkspaces,
                eligibleDevices,
                registry,
                isSharedRoom: ctx.IsSharedRoom,
                canManageBinding: true,
                allowWorkspaceHosts: ctx.AllowWorkspaceHosts,
                includeEligible: !ctx.IsSharedRoom || ctx.AllowWorkspaceHosts,
                sshTargets: eligibleSsh,
                allowSshWorkspaces: ctx.AllowSshWorkspaces,
                allowPersonalSshWorkspaces: ctx.AllowPersonalSshWorkspaces,
                includeEligibleSsh: includeEligibleSsh);
            return (sshView, sshSaveOp, outgoing);
        }

        NodeWorkspaceAlias.TryNormalize(cmd.RootAlias, out var alias);
        string? branch = null;
        if (targetKind is WorkspaceTargetKind.NodeWorktree or WorkspaceTargetKind.NodeClone
            && !string.IsNullOrWhiteSpace(cmd.WorktreeBranch))
        {
            branch = SubagentWorktreeManager.SanitizeBranchName(cmd.WorktreeBranch, Guid.Empty);
        }

        var incoming = new WorkspaceBinding
        {
            Id = prev?.Id ?? Guid.NewGuid(),
            OrgId = caller.OrgId,
            WorkspaceKey = ctx.WorkspaceKey,
            TargetKind = targetKind,
            OwnerPersonId = caller.Id,
            RoomId = ctx.IsSharedRoom ? ctx.RoomId : null,
            DeviceId = cmd.DeviceId!.Value,
            SshTargetId = null,
            RootAlias = alias,
            WorktreeBranch = branch,
            GitCheckpointMode = checkpointMode,
            CreatedAt = now,
            UpdatedAt = now,
        };

        var saveOp = await WorkspaceBindingStore.SaveOpAsync(session, incoming, ct);

        if (prev is not null
            && prev.TargetKind != WorkspaceTargetKind.SshHost
            && (prev.DeviceId != incoming.DeviceId
                || prev.TargetKind != incoming.TargetKind
                || !string.Equals(prev.RootAlias, incoming.RootAlias, StringComparison.Ordinal)))
        {
            outgoing.Add(new CleanupNodeWorkspace(
                prev.OrgId,
                prev.OwnerPersonId,
                prev.DeviceId,
                prev.WorkspaceKey,
                (int)prev.TargetKind,
                prev.RootAlias));
        }

        var view = WorkspaceBindingViews.Build(
            ctx.WorkspaceKey,
            incoming,
            ctx.AllowPersonalDevices,
            ctx.AllowDirectNodeWorkspaces,
            eligibleDevices,
            registry,
            isSharedRoom: ctx.IsSharedRoom,
            canManageBinding: true,
            allowWorkspaceHosts: ctx.AllowWorkspaceHosts,
            includeEligible: !ctx.IsSharedRoom || ctx.AllowWorkspaceHosts,
            sshTargets: eligibleSsh,
            allowSshWorkspaces: ctx.AllowSshWorkspaces,
            allowPersonalSshWorkspaces: ctx.AllowPersonalSshWorkspaces,
            includeEligibleSsh: includeEligibleSsh);
        return (view, saveOp, outgoing);
    }
}
