using Marten;
using Meshstead.Boards;
using Meshstead.Devices;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Devices;

public sealed record WorkspaceHostScopeInput(
    string RoomScope = "SelectedRooms",
    IReadOnlyList<Guid>? AllowedRoomIds = null,
    IReadOnlyList<Guid>? AllowedBoardIds = null,
    bool AllowScheduledJobs = false,
    bool AllowSubagents = true);

public sealed record CreateWorkspaceHostPairCodeRequest(
    string? Name = null,
    WorkspaceHostScopeInput? Scope = null);

public sealed record WorkspaceHostPairCodeCreatedView(
    string Code,
    DateTimeOffset ExpiresAt,
    string ServerUrl,
    string CliCommand);

public sealed record LoadedWorkspaceHostPairCode(
    Organization? Org,
    IReadOnlySet<Guid> ValidOrgRoomIds,
    IReadOnlySet<Guid> ValidOrgBoardIds);

public static class CreateWorkspaceHostPairCodeEndpoint
{
    public static async Task<LoadedWorkspaceHostPairCode> LoadAsync(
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

        return new LoadedWorkspaceHostPairCode(
            await orgRead,
            (await roomsRead).ToHashSet(),
            (await boardsRead).ToHashSet());
    }

    public static ProblemDetails Validate(
        CreateWorkspaceHostPairCodeRequest? cmd,
        [NotBody] LoadedWorkspaceHostPairCode loaded)
    {
        if (loaded.Org is null)
            return Refusals.NotFound();
        if (!loaded.Org.AllowWorkspaceHosts)
        {
            return new ProblemDetails
            {
                Status = StatusCodes.Status403Forbidden,
                Title = WorkspaceHostAccess.DisabledRefusal,
            };
        }
        if (cmd?.Name is { } name && name.Trim().Length > UserDevice.MaxNameLength)
            return Refusals.BadRequest($"Workspace host name must be at most {UserDevice.MaxNameLength} characters.");
        if (cmd?.Scope is { } scope)
        {
            if (!Enum.TryParse<LanBridgeRoomScopeMode>(scope.RoomScope, ignoreCase: true, out var mode))
                return Refusals.BadRequest("Invalid roomScope. Expected 'AllOrgRooms' or 'SelectedRooms'.");
            if (mode == LanBridgeRoomScopeMode.SelectedRooms && scope.AllowedRoomIds is { Count: > 0 } roomIds)
            {
                foreach (var id in roomIds)
                {
                    if (!loaded.ValidOrgRoomIds.Contains(id))
                        return Refusals.BadRequest($"Room '{id}' was not found in this organization.");
                }
            }
            if (scope.AllowedBoardIds is { Count: > 0 } boardIds)
            {
                foreach (var id in boardIds)
                {
                    if (!loaded.ValidOrgBoardIds.Contains(id))
                        return Refusals.BadRequest($"Board '{id}' was not found in this organization.");
                }
            }
        }
        return WolverineContinue.NoProblems;
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePost("/api/admin/workspace-hosts/pair-codes")]
    public static (WorkspaceHostPairCodeCreatedView, Insert<DevicePairingCode>) Post(
        CreateWorkspaceHostPairCodeRequest? cmd,
        [NotBody] Person caller,
        [NotBody] LoadedWorkspaceHostPairCode loaded,
        PublicUrl publicUrl,
        TimeProvider clock)
    {
        var org = loaded.Org!;
        var now = clock.GetUtcNow();
        var (displayCode, _, codeHash) = NodeCrypto.GeneratePairingCode();
        var suggestedName = string.IsNullOrWhiteSpace(cmd?.Name) ? null : cmd.Name.Trim();
        var expiresAt = now + DevicePairingCode.Lifetime;

        var initialScope = cmd?.Scope is { } s
            ? BuildScope(s)
            : new WorkspaceHostScope();

        var doc = new DevicePairingCode
        {
            Id = codeHash,
            OrgId = org.Id,
            PersonId = caller.Id,
            Kind = NodeDeviceKind.WorkspaceHost,
            InitialHostScope = initialScope,
            SuggestedName = suggestedName,
            CreatedAt = now,
            ExpiresAt = expiresAt,
        };

        var serverUrl = publicUrl.Value.ToString().TrimEnd('/');
        var cliCommand = $"meshstead-node pair {serverUrl} {displayCode} --profile workspace-host";

        return (
            new WorkspaceHostPairCodeCreatedView(displayCode, expiresAt, serverUrl, cliCommand),
            Storage.Insert(doc));
    }

    internal static WorkspaceHostScope BuildScope(WorkspaceHostScopeInput s)
    {
        var mode = Enum.Parse<LanBridgeRoomScopeMode>(s.RoomScope, ignoreCase: true);
        return new WorkspaceHostScope
        {
            RoomScope = mode,
            AllowedRoomIds = mode == LanBridgeRoomScopeMode.SelectedRooms
                ? (s.AllowedRoomIds?.Distinct().ToList() ?? [])
                : [],
            AllowedBoardIds = s.AllowedBoardIds?.Distinct().ToList() ?? [],
            AllowScheduledJobs = s.AllowScheduledJobs,
            AllowSubagents = s.AllowSubagents,
        };
    }
}
