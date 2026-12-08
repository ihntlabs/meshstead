using Marten;
using Meshstead.Agents;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Meshstead.Web.Chat;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Preview;

public sealed record ActivePreviewView(
    string Id,
    Guid RoomId,
    string RoomName,
    Guid? ThreadId,
    string? ThreadTitle,
    string? Agent,
    string? AgentName,
    string? Reference,
    IReadOnlyList<int> Ports);

public sealed record StopPreviewRequest(
    Guid RoomId,
    Guid? ThreadId = null,
    string? Reference = null,
    string? Agent = null);

public static class ListActivePreviewsEndpoint
{
    private sealed record Candidate(
        Workspace Workspace,
        Room Room,
        Guid? ThreadId,
        string? Reference,
        string? Agent);

    [WolverineGet("/api/previews/active")]
    public static async Task<IReadOnlyList<ActivePreviewView>> Get(
        [NotBody] Person caller,
        IQuerySession session,
        IOrgSnapshotSource snapshots,
        ISandboxClient sandbox,
        CancellationToken ct)
    {
        var org = await snapshots.GetAsync(new OrgId(caller.OrgId), ct);
        var viewer = new PersonId(caller.Id);

        var rooms = await session.Query<Room>()
            .Where(r => r.OrgId == caller.OrgId && !r.Gone && r.ArchivedAt == null && r.People.Contains(caller.Id))
            .ToListAsync(ct);
        if (rooms.Count == 0) return [];

        var roomsById = rooms.ToDictionary(r => r.Id);
        var roomIds = rooms.Select(r => r.Id).ToList();

        var agents = await session.Query<AgentDefinition>()
            .Where(a => a.OrgId == caller.OrgId)
            .ToListAsync(ct);
        var agentNames = agents.ToDictionary(a => a.Id, a => a.DisplayName, StringComparer.Ordinal);

        var checkpoints = await session.Query<WorkspaceCheckpoint>()
            .Where(c => c.OrgId == caller.OrgId && c.RoomId.IsOneOf(roomIds))
            .OrderByDescending(c => c.LastChangedAt)
            .ThenByDescending(c => c.CreatedAt)
            .Take(200)
            .ToListAsync(ct);

        var candidates = new Dictionary<string, Candidate>(StringComparer.Ordinal);

        foreach (var cp in checkpoints)
        {
            if (candidates.ContainsKey(cp.Workspace)) continue;
            if (!roomsById.TryGetValue(cp.RoomId, out var room)) continue;
            if (!Scope.TryParse(cp.Scope, out var scope)) continue;
            var ws = new Workspace(cp.Workspace, scope);
            if (!Workspaces.ViewerMayRead(ws, viewer, org)) continue;

            candidates[ws.Key] = new Candidate(ws, room, cp.ThreadId, cp.TurnId.ToString("N"), cp.Agent);
        }

        foreach (var room in rooms)
        {
            if (room.Kind == RoomKind.Shared)
            {
                var ws = new Workspace(WorkspaceKey.ForRoom(room.Id), Scope.Room(new RoomId(room.Id)));
                if (!candidates.ContainsKey(ws.Key) && Workspaces.ViewerMayRead(ws, viewer, org))
                    candidates[ws.Key] = new Candidate(ws, room, room.MainThreadId, null, null);
            }
            else if (room.Kind == RoomKind.Private)
            {
                if (Workspaces.TryOfPrivateRoom(room.People, room.Agents) is { } ws
                    && !candidates.ContainsKey(ws.Key)
                    && Workspaces.ViewerMayRead(ws, viewer, org))
                {
                    var agent = room.Agents.FirstOrDefault();
                    candidates[ws.Key] = new Candidate(ws, room, room.MainThreadId, null, agent);
                }
            }
        }

        if (candidates.Count == 0) return [];

        using var throttle = new SemaphoreSlim(8);
        var results = await Task.WhenAll(candidates.Values.Select(async candidate =>
        {
            await throttle.WaitAsync(ct);
            try
            {
                var ports = await sandbox.ListPortsAsync(candidate.Workspace.Key, ct);
                return (candidate, ports);
            }
            catch (SandboxUnavailableException)
            {
                return (candidate, ports: new ListeningPorts([], Running: false));
            }
            finally
            {
                throttle.Release();
            }
        }));

        var active = results.Where(r => r.ports.Running && r.ports.Ports.Count > 0).ToList();
        if (active.Count == 0) return [];

        var threadIds = active
            .Select(a => a.candidate.ThreadId)
            .Where(id => id.HasValue)
            .Select(id => id!.Value)
            .Distinct()
            .ToArray();

        var threadsById = threadIds.Length > 0
            ? (await session.LoadManyAsync<ConversationThread>(ct, threadIds)).ToDictionary(t => t.Id)
            : new Dictionary<Guid, ConversationThread>();

        return active
            .Select(a =>
            {
                var c = a.candidate;
                var threadTitle = c.ThreadId is { } tid && threadsById.TryGetValue(tid, out var t) ? t.Title : null;
                var agentName = c.Agent is not null && agentNames.TryGetValue(c.Agent, out var name) ? name : c.Agent;
                var viewId = $"{c.Room.Id:N}:{c.Reference ?? c.Agent ?? "room"}";
                return new ActivePreviewView(
                    viewId,
                    c.Room.Id,
                    c.Room.Name,
                    c.ThreadId,
                    threadTitle,
                    c.Agent,
                    agentName,
                    c.Reference,
                    a.ports.Ports);
            })
            .OrderBy(v => v.RoomName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(v => v.AgentName ?? "", StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}

public static class StopPreviewEndpoint
{
    public static async Task<(ProblemDetails, Workspace?)> LoadAsync(
        StopPreviewRequest request,
        [NotBody] Person caller,
        IQuerySession session,
        CheckpointStore checkpoints,
        IOrgSnapshotSource snapshots,
        ILoggerFactory logs,
        CancellationToken ct)
    {
        var room = await session.LoadAsync<Room>(request.RoomId, ct);
        if (room is null || room.Gone || room.OrgId != caller.OrgId || !room.People.Contains(caller.Id))
            return (Refusals.NotFound(), null);

        Workspace? workspace = null;
        if (request.ThreadId is { } tid && !string.IsNullOrWhiteSpace(request.Reference))
        {
            var (gate, thread, _) = await session.MemberOfThreadAsync(tid, caller, ct);
            if (!ReferenceEquals(gate, WolverineContinue.NoProblems)) return (gate, null);
            var (refusal, checkpoint) = await WorkspacePanelAccess.CheckAsync(
                thread!, request.Reference, caller, session, checkpoints, snapshots,
                logs.CreateLogger("Meshstead.Web.Chat.WorkspacePanel"), ct);
            if (!ReferenceEquals(refusal, WolverineContinue.NoProblems)) return (refusal, null);
            if (Scope.TryParse(checkpoint!.Scope, out var ckScope))
                workspace = new Workspace(checkpoint.Workspace, ckScope);
        }
        else if (room.Kind == RoomKind.Shared)
        {
            workspace = new Workspace(WorkspaceKey.ForRoom(room.Id), Scope.Room(new RoomId(room.Id)));
        }
        else if (room.Kind == RoomKind.Private)
        {
            workspace = Workspaces.TryOfPrivateRoom(room.People, room.Agents);
        }

        if (workspace is null && request.ThreadId is { } cardTid && !string.IsNullOrWhiteSpace(request.Agent))
            workspace = await OpenPreviewEndpoint.TryResolveCardWorkspaceAsync(cardTid, request.Agent.Trim(), caller.OrgId, session, ct);

        if (workspace is null) return (Refusals.NotFound(), null);

        var org = await snapshots.GetAsync(new OrgId(caller.OrgId), ct);
        return Workspaces.ViewerMayRead(workspace, new PersonId(caller.Id), org)
            ? (WolverineContinue.NoProblems, workspace)
            : (Refusals.NotFound(), null);
    }

    [WolverinePost("/api/previews/stop")]
    public static async Task<(IResult, OutgoingMessages)> Post(
        StopPreviewRequest request,
        [NotBody] Workspace workspace,
        [NotBody] Person caller,
        IDocumentSession session,
        ISandboxClient sandbox,
        PreviewSessionStore sessions,
        TimeProvider clock,
        CancellationToken ct)
    {
        try
        {
            var listed = await sandbox.ListProcessesAsync(workspace.Key, ct);
            foreach (var proc in listed.Processes)
            {
                if (string.Equals(proc.Status, BackgroundProcessStatuses.Running, StringComparison.OrdinalIgnoreCase))
                {
                    try { await sandbox.KillProcessAsync(workspace.Key, proc.Id, ct); }
                    catch (SandboxUnavailableException) { }
                }
            }
        }
        catch (SandboxUnavailableException)
        {
            // Continue to StopAsync and DB/session cleanup.
        }

        var watches = await session.Query<BackgroundProcessWatch>()
            .Where(w => w.OrgId == caller.OrgId && w.WorkspaceKey == workspace.Key && w.Status == BackgroundProcessWatchStatus.Watching)
            .ToListAsync(ct);

        var outgoing = new OutgoingMessages();
        var now = clock.GetUtcNow();
        foreach (var watch in watches)
        {
            watch.Status = BackgroundProcessWatchStatus.Cancelled;
            watch.CompletedAt = now;
            session.Store(watch);
            outgoing.Add(new ThreadActivityChangedNotice(watch.ThreadId, watch.RoomId));
        }

        await sandbox.StopAsync(workspace.Key, ct);
        sessions.RevokeForWorkspace(workspace.Key);
        return (TypedResults.NoContent(), outgoing);
    }
}

public static class StopBackgroundProcessEndpoint
{
    public static async Task<(ProblemDetails, BackgroundProcessWatch?)> LoadAsync(
        Guid threadId,
        string processId,
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct)
    {
        var (gate, _, _) = await session.MemberOfThreadAsync(threadId, caller, ct);
        if (!ReferenceEquals(gate, WolverineContinue.NoProblems)) return (gate, null);

        var watch = await session.Query<BackgroundProcessWatch>()
            .FirstOrDefaultAsync(w => w.OrgId == caller.OrgId && w.ThreadId == threadId && w.ProcessId == processId, ct);
        if (watch is null) return (Refusals.NotFound(), null);

        return (WolverineContinue.NoProblems, watch);
    }

    public static ProblemDetails Validate([NotBody] BackgroundProcessWatch watch, [NotBody] Person caller)
    {
        if (watch.SpeakerId != caller.Id && caller.Role != OrgRole.Admin)
            return Refusals.Forbidden();
        return WolverineContinue.NoProblems;
    }

    [WolverinePost("/api/threads/{threadId}/processes/{processId}/stop")]
    public static async Task<(IResult, OutgoingMessages)> Post(
        Guid threadId,
        string processId,
        [NotBody] BackgroundProcessWatch watch,
        IDocumentSession session,
        ISandboxClient sandbox,
        TimeProvider clock,
        CancellationToken ct)
    {
        try
        {
            await sandbox.KillProcessAsync(watch.WorkspaceKey, watch.ProcessId, ct);
        }
        catch (SandboxUnavailableException)
        {
            // Best-effort kill; still mark watch cancelled so the UI clears.
        }

        var outgoing = new OutgoingMessages();
        if (watch.Status == BackgroundProcessWatchStatus.Watching)
        {
            watch.Status = BackgroundProcessWatchStatus.Cancelled;
            watch.CompletedAt = clock.GetUtcNow();
            session.Store(watch);
            outgoing.Add(new ThreadActivityChangedNotice(threadId, watch.RoomId));
        }

        return (TypedResults.NoContent(), outgoing);
    }
}
