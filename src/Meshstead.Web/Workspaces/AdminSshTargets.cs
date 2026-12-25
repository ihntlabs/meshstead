using Marten;
using Meshstead.Boards;
using Meshstead.Connections;
using Meshstead.Devices;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Tools;
using Meshstead.Web.Auth;
using Meshstead.Web.Devices;
using Meshstead.WorkspaceBindings;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Attributes;
using Wolverine.Http;
using Wolverine.Marten;

namespace Meshstead.Web.WorkspaceBindings;

public static class ListAdminSshTargetsEndpoint
{
    public sealed record Loaded(Organization? Org, IReadOnlyList<SshWorkspaceTarget> Targets);

    public static async Task<Loaded> LoadAsync(
        [NotBody] Person caller,
        IQuerySession session,
        SshWorkspaceTargetStore targets,
        CancellationToken ct)
    {
        var org = await session.LoadAsync<Organization>(caller.OrgId, ct);
        var list = await targets.ListOrgSharedAsync(caller.OrgId, ct);
        return new Loaded(org, list);
    }

    [NonTransactional]
    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/ssh-targets")]
    public static AdminSshTargetsResponse Get([NotBody] Loaded loaded) =>
        new(
            loaded.Org?.AllowSshWorkspaces ?? true,
            loaded.Org?.AllowPersonalSshWorkspaces ?? true,
            [.. loaded.Targets.Select(AdminSshTargetView.From)]);
}

public static class ProbeAdminSshTargetEndpoint
{
    public static Task<Organization?> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.LoadAsync<Organization>(caller.OrgId, ct);

    public static ProblemDetails Validate(ProbeSshTargetRequest? cmd, [NotBody] Organization? org)
    {
        if (org is not { AllowSshWorkspaces: true })
            return new ProblemDetails { Status = StatusCodes.Status403Forbidden, Title = SshWorkspaceTargetAccess.DisabledRefusal };
        if (cmd is null)
            return Refusals.BadRequest("Host is required.");
        if (!SshWorkspaceTarget.TryNormalizeHost(cmd.Host, out _, out var hostErr))
            return Refusals.BadRequest(hostErr ?? "Host is required.");
        var port = cmd.Port ?? 22;
        if (!SshWorkspaceTarget.IsValidPort(port))
            return Refusals.BadRequest("Port must be between 1 and 65535.");
        return WolverineContinue.NoProblems;
    }

    public static async Task<(ProblemDetails, SshHostProbeView?)> BeforeAsync(
        ProbeSshTargetRequest cmd,
        [NotBody] Person caller,
        ISshHostProber prober,
        CancellationToken ct)
    {
        var port = cmd.Port ?? 22;
        try
        {
            var result = await prober.ProbeAsync(caller.OrgId, cmd.Host, port, isPersonal: false, cmd.AllowSelfHost, ct);
            return (WolverineContinue.NoProblems, SshHostProbeView.From(result));
        }
        catch (FetchRefusedException ex)
        {
            return (Refusals.BadRequest(ex.Message), null);
        }
        catch (SandboxUnavailableException ex)
        {
            return (new ProblemDetails { Status = StatusCodes.Status502BadGateway, Title = ex.Message }, null);
        }
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePost("/api/admin/ssh-targets/probe")]
    public static SshHostProbeView Post(ProbeSshTargetRequest cmd, [NotBody] SshHostProbeView view) => view;
}

public static class CreateAdminSshTargetEndpoint
{
    public sealed record Loaded(
        Organization? Org,
        IReadOnlySet<Guid> ValidOrgRoomIds,
        IReadOnlySet<Guid> ValidOrgBoardIds);

    public static async Task<Loaded> LoadAsync(
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct)
    {
        var batch = session.CreateBatchQuery();
        var orgRead = batch.Load<Organization>(caller.OrgId);
        var roomsRead = batch.Query<Room>()
            .Where(r => r.OrgId == caller.OrgId && r.Kind == RoomKind.Shared && r.ArchivedAt == null && r.DeletingAt == null)
            .Select(r => r.Id)
            .ToList();
        var boardsRead = batch.Query<WorkBoard>()
            .Where(b => b.OrgId == caller.OrgId && !b.Archived)
            .Select(b => b.Id)
            .ToList();
        await batch.Execute(ct);
        return new Loaded(await orgRead, (await roomsRead).ToHashSet(), (await boardsRead).ToHashSet());
    }

    public static ProblemDetails Validate(
        CreateAdminSshTargetRequest? cmd,
        [NotBody] Loaded loaded)
    {
        if (loaded.Org is not { AllowSshWorkspaces: true })
            return new ProblemDetails { Status = StatusCodes.Status403Forbidden, Title = SshWorkspaceTargetAccess.DisabledRefusal };
        if (cmd is null)
            return Refusals.BadRequest("SSH target payload is required.");
        if (!SshWorkspaceTarget.TryNormalizeName(cmd.Name, out _, out var nameErr))
            return Refusals.BadRequest(nameErr!);
        if (!SshWorkspaceTarget.TryNormalizeHost(cmd.Host, out _, out var hostErr))
            return Refusals.BadRequest(hostErr!);
        if (!SshWorkspaceTarget.IsValidPort(cmd.Port))
            return Refusals.BadRequest("Port must be between 1 and 65535.");
        if (!SshWorkspaceTarget.TryValidateUsername(cmd.Username, out _, out var userErr))
            return Refusals.BadRequest(userErr!);
        if (!SshWorkspaceTarget.TryNormalizeRootPath(cmd.RootPath, out _, out var rootErr))
            return Refusals.BadRequest(rootErr!);
        if (!SshWorkspaceTarget.TryValidateHostKey(cmd.PinnedHostKeyType, cmd.PinnedHostKeyBase64, out _, out var keyErr))
            return Refusals.BadRequest(keyErr!);
        if (cmd.Scope is { } scope)
        {
            if (ValidateScope(scope, loaded.ValidOrgRoomIds, loaded.ValidOrgBoardIds) is { } scopeProblem)
                return scopeProblem;
        }
        return WolverineContinue.NoProblems;
    }

    internal static ProblemDetails? ValidateScope(
        WorkspaceHostScopeInput cmd,
        IReadOnlySet<Guid> validRoomIds,
        IReadOnlySet<Guid> validBoardIds)
    {
        if (!Enum.TryParse<LanBridgeRoomScopeMode>(cmd.RoomScope, ignoreCase: true, out var mode))
            return Refusals.BadRequest("Invalid roomScope. Expected 'AllOrgRooms' or 'SelectedRooms'.");
        if (mode == LanBridgeRoomScopeMode.SelectedRooms && cmd.AllowedRoomIds is { Count: > 0 } roomIds)
        {
            foreach (var id in roomIds)
            {
                if (!validRoomIds.Contains(id))
                    return Refusals.BadRequest($"Room '{id}' was not found in this organization.");
            }
        }
        if (cmd.AllowedBoardIds is { Count: > 0 } boardIds)
        {
            foreach (var id in boardIds)
            {
                if (!validBoardIds.Contains(id))
                    return Refusals.BadRequest($"Board '{id}' was not found in this organization.");
            }
        }
        return null;
    }

    public static async Task<(ProblemDetails, AdminSshTargetView?, SshWorkspaceTarget?, SecretBlob?)> BeforeAsync(
        CreateAdminSshTargetRequest cmd,
        [NotBody] Person caller,
        ISshHostProber prober,
        SshWorkspaceTargetStore store,
        TimeProvider clock,
        CancellationToken ct)
    {
        ResolvedSshAddress resolved;
        try
        {
            resolved = await prober.ResolveAndCheckAsync(
                caller.OrgId,
                cmd.Host,
                cmd.Port,
                isPersonal: false,
                cmd.AllowSelfHost,
                pinnedAddresses: null,
                ct);
        }
        catch (FetchRefusedException ex)
        {
            return (Refusals.BadRequest(ex.Message), null, null, null);
        }

        var scope = cmd.Scope is not null
            ? CreateWorkspaceHostPairCodeEndpoint.BuildScope(cmd.Scope)
            : new WorkspaceHostScope();
        var now = clock.GetUtcNow();

        if (!store.TryBuildTargetWithSealedKey(
                caller.OrgId,
                ownerPersonId: null,
                cmd.Name,
                resolved.NormalizedHost,
                resolved.Port,
                cmd.Username,
                cmd.RootPath,
                cmd.GenerateKey,
                cmd.PrivateKeyPem,
                cmd.PinnedHostKeyType,
                cmd.PinnedHostKeyBase64,
                resolved.IsInternalHost,
                cmd.AllowSelfHost,
                resolved.AllAddresses,
                scope,
                now,
                out var target,
                out var blob,
                out var buildError)
            || target is null
            || blob is null)
        {
            return (Refusals.BadRequest(buildError ?? "Could not create SSH workspace target."), null, null, null);
        }

        return (WolverineContinue.NoProblems, AdminSshTargetView.From(target), target, blob);
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePost("/api/admin/ssh-targets")]
    public static (AdminSshTargetView, IEnumerable<IMartenOp>) Post(
        CreateAdminSshTargetRequest cmd,
        [NotBody] AdminSshTargetView view,
        [NotBody] SshWorkspaceTarget target,
        [NotBody] SecretBlob blob,
        [NotBody] Person caller,
        TimeProvider clock)
    {
        var audit = OrgAudit.Of(caller.OrgId, OrgAuditKind.LanBridgesToggled, caller.Id, clock.GetUtcNow());
        return (view, [MartenOps.Insert(blob), MartenOps.Insert(target), MartenOps.Insert(audit)]);
    }
}

public static class PutAdminSshTargetScopeEndpoint
{
    public sealed record Loaded(
        SshWorkspaceTarget? Target,
        IReadOnlySet<Guid> ValidOrgRoomIds,
        IReadOnlySet<Guid> ValidOrgBoardIds,
        IReadOnlyList<WorkspaceBinding> Bindings);

    public static async Task<Loaded> LoadAsync(
        Guid targetId,
        [NotBody] Person caller,
        IQuerySession session,
        SshWorkspaceTargetStore targets,
        WorkspaceBindingStore bindings,
        CancellationToken ct)
    {
        var target = await targets.GetAsync(caller.OrgId, targetId, ct);
        if (target is { IsPersonal: true })
            target = null;

        var batch = session.CreateBatchQuery();
        var roomsRead = batch.Query<Room>()
            .Where(r => r.OrgId == caller.OrgId && r.Kind == RoomKind.Shared && r.ArchivedAt == null && r.DeletingAt == null)
            .Select(r => r.Id)
            .ToList();
        var boardsRead = batch.Query<WorkBoard>()
            .Where(b => b.OrgId == caller.OrgId && !b.Archived)
            .Select(b => b.Id)
            .ToList();
        await batch.Execute(ct);

        var targetBindings = target is not null
            ? await bindings.ListBySshTargetAsync(caller.OrgId, target.Id, ct)
            : [];

        return new Loaded(target, (await roomsRead).ToHashSet(), (await boardsRead).ToHashSet(), targetBindings);
    }

    public static ProblemDetails Validate(
        WorkspaceHostScopeInput? cmd,
        [NotBody] Loaded loaded)
    {
        if (loaded.Target is null)
            return Refusals.NotFound();
        if (cmd is null)
            return Refusals.BadRequest("Scope payload is required.");
        return CreateAdminSshTargetEndpoint.ValidateScope(cmd, loaded.ValidOrgRoomIds, loaded.ValidOrgBoardIds)
            ?? WolverineContinue.NoProblems;
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/admin/ssh-targets/{targetId:guid}/scope")]
    public static (WorkspaceHostScopeView, IEnumerable<IMartenOp>) Put(
        WorkspaceHostScopeInput cmd,
        [NotBody] Person caller,
        [NotBody] Loaded loaded,
        TimeProvider clock)
    {
        var target = loaded.Target!;
        var now = clock.GetUtcNow();
        var nextScope = CreateWorkspaceHostPairCodeEndpoint.BuildScope(cmd);
        target.HostScope = nextScope;
        target.UpdatedAt = now;

        var audit = OrgAudit.Of(caller.OrgId, OrgAuditKind.LanBridgesToggled, caller.Id, now);
        List<IMartenOp> ops = [MartenOps.Update(target), MartenOps.Insert(audit)];
        foreach (var b in loaded.Bindings)
        {
            if (b.RoomId is { } roomId && !WorkspaceHostAccess.IsRoomAllowed(roomId, nextScope))
                ops.Add(MartenOps.Delete<WorkspaceBinding>(b.Id));
        }

        return (WorkspaceHostScopeView.From(nextScope), ops);
    }
}

public static class TestAdminSshTargetEndpoint
{
    public static async Task<(ProblemDetails, SshWorkspaceTarget?)> LoadAsync(
        Guid targetId,
        [NotBody] Person caller,
        SshWorkspaceTargetStore targets,
        CancellationToken ct)
    {
        var target = await targets.GetAsync(caller.OrgId, targetId, ct);
        if (target is null || target.IsPersonal)
            return (Refusals.NotFound(), null);
        return (WolverineContinue.NoProblems, target);
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePost("/api/admin/ssh-targets/{targetId:guid}/test")]
    public static async Task<(SshTargetTestView, IMartenOp)> Post(
        [NotBody] SshWorkspaceTarget target,
        SshWorkspaceTargetStore targets,
        ISshHostProber prober,
        TimeProvider clock,
        CancellationToken ct)
    {
        var pem = await targets.OpenPrivateKeyAsync(target, ct);
        if (string.IsNullOrEmpty(pem))
            return (new SshTargetTestView(false, "Saved SSH private key could not be decrypted.", null), MartenOps.Nothing());

        var result = await prober.TestConnectionAsync(target, pem, ct);
        if (!result.Ok)
            return (SshTargetTestView.From(result), MartenOps.Nothing());

        var verifiedAt = result.VerifiedAt ?? clock.GetUtcNow();
        target.LastVerifiedAt = verifiedAt;
        target.UpdatedAt = verifiedAt;
        return (new SshTargetTestView(true, result.Message, verifiedAt), MartenOps.Update(target));
    }
}

public static class DeleteAdminSshTargetEndpoint
{
    public sealed record Loaded(SshWorkspaceTarget? Target, IReadOnlyList<WorkspaceBinding> Bindings);

    public static async Task<(ProblemDetails, Loaded?)> LoadAsync(
        Guid targetId,
        [NotBody] Person caller,
        SshWorkspaceTargetStore targets,
        WorkspaceBindingStore bindings,
        CancellationToken ct)
    {
        var target = await targets.GetAsync(caller.OrgId, targetId, ct);
        if (target is null || target.IsPersonal)
            return (Refusals.NotFound(), null);
        var bound = await bindings.ListBySshTargetAsync(caller.OrgId, target.Id, ct);
        return (WolverineContinue.NoProblems, new Loaded(target, bound));
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverineDelete("/api/admin/ssh-targets/{targetId:guid}"), EmptyResponse]
    public static IEnumerable<IMartenOp> Delete(
        [NotBody] Loaded loaded,
        [NotBody] Person caller,
        TimeProvider clock)
    {
        var target = loaded.Target!;
        List<IMartenOp> ops = [MartenOps.Delete<SshWorkspaceTarget>(target.Id)];
        if (target.SecretBlobId != Guid.Empty)
            ops.Add(MartenOps.Delete<SecretBlob>(target.SecretBlobId));
        foreach (var b in loaded.Bindings)
            ops.Add(MartenOps.Delete<WorkspaceBinding>(b.Id));
        ops.Add(MartenOps.Insert(OrgAudit.Of(caller.OrgId, OrgAuditKind.LanBridgesToggled, caller.Id, clock.GetUtcNow())));
        return ops;
    }
}
